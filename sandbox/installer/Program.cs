using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// This process never imports Python, opens an archive, or follows a worker-selected
// host path. Network access ends before the installer starts unpacking the wheels.
if (args.Length != 3 || !Regex.IsMatch(args[0], @"\Ainstall-[0-9a-f]{32}\z") ||
    !Regex.IsMatch(args[1], @"\A[a-z0-9][a-z0-9-]{0,39}\z") ||
    args[2] is not ("3.12.16" or "3.14.6"))
    throw new ArgumentException("Expected installation id, profile and CPython version");
var root = Directory.GetParent(AppContext.BaseDirectory.TrimEnd('\\'))!.Parent!.FullName;
var input = Path.Combine(root, "install", args[0]);
var profile = Path.Combine(root, "profiles", args[1]);
var site = Path.Combine(profile, "Lib", "site-packages");
if (Directory.Exists(site) || File.Exists(Path.Combine(profile, "READY")))
    throw new IOException("The destination must be new");
foreach (var path in new[] {root, Path.Combine(root, "profiles"), profile, input})
    if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
        throw new IOException("Unexpected link in installation path");
Directory.CreateDirectory(site);
var psi = new ProcessStartInfo(Path.Combine(root, "tools", "worker", "LabBox.exe")) {
    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = input,
    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
};
psi.Environment.Clear();
foreach (var key in new[]{"SystemRoot","WINDIR","SystemDrive","PROCESSOR_ARCHITECTURE","NUMBER_OF_PROCESSORS"})
    psi.Environment[key] = Environment.GetEnvironmentVariable(key);
string python = Path.Combine(root,"python",$"cpython-{args[2]}-windows-x86_64-none","python.exe");
foreach (var arg in new[] {args[0], python, "-I", "-S", "-B", "-u", "install.py"})
    psi.ArgumentList.Add(arg);
using var timeout = new CancellationTokenSource(TimeSpan.FromHours(3));
using var process = Process.Start(psi)!;
using var stop = timeout.Token.Register(() => { if (!process.HasExited) process.Kill(); });
var stderr = Report(process.StandardError);
try {
    using var http = new HttpClient(new HttpClientHandler {
        AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false, UseProxy = false
    }) { Timeout = TimeSpan.FromMinutes(10) };
    using var source = new BufferedStream(process.StandardOutput.BaseStream, 65536);
    var sink = process.StandardInput.BaseStream;
    byte[] buffer = new byte[65536];
    int requests = 0, files = 0;
    long remaining = 6L << 30, download = 4L << 30;
    bool offline = false, locked = false;
    while (true) {
        int n = 0;
        while (n < buffer.Length) {
            int x = source.ReadByte();
            if (x == -1) throw new EndOfStreamException("Installer exited early");
            if (x == 10) break;
            buffer[n++] = (byte)x;
        }
        if (n == buffer.Length) throw new InvalidDataException("Oversize message");
        using var frame = JsonDocument.Parse(buffer.AsMemory(0,n));
        var msg = frame.RootElement;
        string op = msg.GetProperty("op").GetString()!;
        if (op == "get" && !offline && ++requests <= 4096) {
            string url = msg.GetProperty("url").GetString()!;
            if (!Regex.IsMatch(url, @"\Ahttps://(pypi\.org/simple/[a-zA-Z0-9_.-]+/|files\.pythonhosted\.org/packages/[0-9a-f/]+/[\w.+%-]+\.whl(\.metadata)?)\z",
                    RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                throw new InvalidDataException("Only public PyPI indexes and wheel downloads are allowed");
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (req.RequestUri!.Host == "pypi.org")
                req.Headers.Accept.ParseAdd("application/vnd.pypi.simple.v1+json");
            using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode && (int)response.StatusCode != 404)
                throw new HttpRequestException($"Registry returned {(int)response.StatusCode}");
            string type = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            sink.Write(Encoding.ASCII.GetBytes(JsonSerializer.Serialize(new {status=(int)response.StatusCode, type})+"\n"));
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            int length;
            while ((length = await stream.ReadAsync(buffer,timeout.Token)) > 0) {
                if ((download -= length) < 0) throw new IOException("Download limit exceeded");
                sink.Write(BitConverter.GetBytes(length));
                sink.Write(buffer,0,length);
            }
            sink.Write(BitConverter.GetBytes(0));
            sink.Flush();
        } else if (op == "offline" && !offline) {
            offline = true;
            process.StandardInput.Close();
        } else if (op == "lock" && offline && !locked) {
            using var writer = new StreamWriter(File.Open(Path.Combine(profile,"requirements.lock"), FileMode.CreateNew, FileAccess.Write));
            int count = 0;
            foreach (var pin in msg.GetProperty("pins").EnumerateArray()) {
                string line = pin.GetString()!;
                if (!Regex.IsMatch(line, @"\A[a-z0-9.-]+==[a-zA-Z0-9.!+_-]+ --hash=sha256:[a-f0-9]{64}\z"))
                    throw new InvalidDataException("Invalid lock entry");
                writer.WriteLine(line);
                count++;
            }
            locked = count > 0;
        } else if (op == "file" && locked && ++files <= 250000) {
            string relative = msg.GetProperty("path").GetString()!;
            long length = msg.GetProperty("size").GetInt64();
            if (length < 0 || (remaining -= length) < 0 || relative.Length > 1024 ||
                relative.Split('/').Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' ') ||
                    p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    Regex.IsMatch(p, @"\A(con|nul|aux|prn|com[0-9¹²³]|lpt[0-9¹²³])(\.|$)",RegexOptions.IgnoreCase)))
                throw new InvalidDataException("Invalid package entry");
            string dest = Path.GetFullPath(relative,site);
            if (!dest.StartsWith(site+"\\",StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("File outside site-packages");
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            using var output = File.Open(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            while (length > 0) {
                int size = (int)Math.Min(buffer.Length,length);
                source.ReadExactly(buffer,0,size);
                output.Write(buffer,0,size);
                length -= size;
            }
        } else if (op == "done" && locked && files > 0) {
            await process.WaitForExitAsync(timeout.Token);
            await stderr;
            if (process.ExitCode != 0) throw new InvalidDataException("Worker failed");
            Console.WriteLine($"Installed {files} files in {args[1]}");
            return;
        } else throw new InvalidDataException("Invalid installer state");
    }
} finally {
    if (!process.HasExited) process.Kill();
    await stderr;
}

static async Task Report(StreamReader reader) {
    var chars = new char[4096];
    int n, remaining = 65536;
    while ((n = await reader.ReadAsync(chars)) != 0) {
        for (int i=0; i<n && remaining>0; i++,remaining--)
            Console.Error.Write(char.IsControl(chars[i]) && chars[i]!='\n' ? ' ' : chars[i]);
    }
}
