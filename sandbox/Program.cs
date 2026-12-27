using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// Host-side bridge: only a local, fixed set of JSON routes reaches the worker.
// Never interpret a worker response as a file name, command, redirect or header.
var root = Directory.GetParent(AppContext.BaseDirectory.TrimEnd('\\'))!.Parent!.FullName;
var launcher = Path.Combine(AppContext.BaseDirectory, "LabBox.exe");
if (args.Length < 2) throw new ArgumentException("Specify an engine or a Python workload");
var id = args[0];
var worker = new ProcessStartInfo(launcher) {
    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
    RedirectStandardOutput = true, RedirectStandardError = true,
    StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
    WorkingDirectory = AppContext.BaseDirectory
};
worker.Environment.Clear();
foreach (var key in new[]{"SystemRoot","WINDIR","SystemDrive","PROCESSOR_ARCHITECTURE","NUMBER_OF_PROCESSORS"})
    worker.Environment[key] = Environment.GetEnvironmentVariable(key);
worker.Environment["R_LIBS_USER"] = Path.Combine(root,"R","library");
worker.ArgumentList.Add(id);

if (id == "platform" || Regex.IsMatch(id, @"\Aprofile-[a-z0-9-]{1,40}\z")) {
    var env = id == "platform" ? Path.Combine(root,"platform") : Path.Combine(root,"profiles",id[8..]);
    if (id != "platform" && !File.Exists(Path.Combine(env,"READY")))
        throw new InvalidOperationException("Profile not ready");
    worker.ArgumentList.Add(Path.Combine(env,"Scripts","python.exe"));
    worker.ArgumentList.Add("-I");
    worker.ArgumentList.Add("-B");
    foreach (var arg in args.Skip(1)) worker.ArgumentList.Add(arg);
    worker.WorkingDirectory = env;
    using var workload = Process.Start(worker)!;
    workload.StandardInput.Close();
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
    try {
        await Task.WhenAll(Pump(workload.StandardOutput.BaseStream, Console.OpenStandardOutput(),timeout.Token),
            Pump(workload.StandardError.BaseStream,Console.OpenStandardError(),timeout.Token),
            workload.WaitForExitAsync(timeout.Token));
        return workload.ExitCode;
    }
    finally { if (!workload.HasExited) workload.Kill(); }
}
if (args.Length != 3 || !Regex.IsMatch(args[1], @"\A[a-f0-9]{32}\z") ||
    !int.TryParse(args[2], out int port) || port < 1024 || port > 65535)
    throw new ArgumentException("Expected engine, snapshot and port");
using var rDrive = id=="r" ? new RDrive(root) : null;
if (rDrive != null) worker.Environment["R_LIBS_USER"]=rDrive.Name+@"\library";
var dir = Path.Combine(root,"engines","versions",args[1],id);
worker.WorkingDirectory = dir;
string[] command = id switch {
    "python" => [Path.Combine(root,"ai","Scripts","python.exe"),"-B","-s","-u","pipe_worker.py"],
    "r" => [rDrive!.Name+@"\4.6.2\bin\Rscript.exe","--vanilla","pipe_worker.R"],
    "rust" => [Path.Combine(dir,"aimran-resource-engine.exe"),"--port",port.ToString()],
    _ => throw new ArgumentException("Unknown engine")
};
foreach (var arg in command) worker.ArgumentList.Add(arg);
using var child = Process.Start(worker)!;
var errorPump = Pump(child.StandardError.BaseStream,Console.OpenStandardError(),CancellationToken.None);
try {
    var builder = WebApplication.CreateSlimBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(k => {
        k.Listen(IPAddress.Loopback,port);
        k.Limits.MaxRequestBodySize = 8 * 1024 * 1024;
        k.Limits.MaxConcurrentConnections = 32;
        k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
    });
    await using var app = builder.Build();
    using var slot = new SemaphoreSlim(1,1);
    var output = new FramedReader(child.StandardOutput.BaseStream);
    async Task<Reply> Exchange(string method, string path, string body, CancellationToken ct) {
        var line = JsonSerializer.Serialize(new { method, path, body });
        await child.StandardInput.WriteLineAsync(line.AsMemory(),ct);
        var message = await output.Read(ct);
        var reply = JsonSerializer.Deserialize<Reply>(message) ?? throw new InvalidDataException();
        if (reply.status is < 200 or > 599 || reply.body is null) throw new InvalidDataException();
        // Axum error handlers may return plain text. Discard it without losing
        // the next message on an otherwise well-framed stream.
        try {
            using var doc = JsonDocument.Parse(reply.body);
            return reply;
        } catch (JsonException) when (reply.status >= 400) {
            return new Reply(reply.status, """{"error":"Worker rejected the request"}""");
        }
    }
    // Don't accept requests until the isolated process has actually answered.
    using (var ready = new CancellationTokenSource(TimeSpan.FromMinutes(20))) {
        var result=await Exchange("GET","/health","",ready.Token);
        if (result.status != 200) throw new InvalidOperationException("Worker not ready");
    }
    app.Run(async ctx => {
        var req=ctx.Request;
        var path=req.Path.Value ?? "";
        if(req.Host.Host is not ("127.0.0.1" or "localhost") || req.Headers.ContainsKey("Origin") ||
            req.Method is not ("GET" or "POST") ||
            !(path=="/health" || path.StartsWith("/api/",StringComparison.Ordinal)) ||
            (path.StartsWith("/api/code",StringComparison.OrdinalIgnoreCase) &&
                !(path=="/api/code/packages" && req.Method=="GET"))) {
            ctx.Response.StatusCode=403; return;
        }
        if(req.Method=="POST" && req.ContentLength!=0 && !req.HasJsonContentType()){
            ctx.Response.StatusCode=415;return;
        }
        if(!await slot.WaitAsync(TimeSpan.FromSeconds(2),ctx.RequestAborted)){
            ctx.Response.StatusCode=503; return;
        }
        try {
            using var input = new StreamReader(req.Body, Encoding.UTF8);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var body=await input.ReadToEndAsync(timeout.Token);
            Reply reply;
            try { reply=await Exchange(req.Method,path+req.QueryString,body,timeout.Token); }
            catch(Exception) {
                // Never reuse a stream whose framing is uncertain.
                ctx.Response.StatusCode=502;
                app.Lifetime.StopApplication(); return;
            }
            ctx.Response.StatusCode=reply.status;
            ctx.Response.ContentType="application/json";
            ctx.Response.Headers.XContentTypeOptions="nosniff";
            await ctx.Response.WriteAsync(reply.body,timeout.Token);
        } finally { slot.Release(); }
    });
    var serving=app.RunAsync();
    await Task.WhenAny(serving,child.WaitForExitAsync(),errorPump);
    app.Lifetime.StopApplication();
    await serving;
    return child.HasExited ? child.ExitCode : 0;
} finally { if(!child.HasExited) child.Kill(); }

static async Task Pump(Stream source,Stream output,CancellationToken ct) {
    byte[] block = new byte[8192];
    int remaining=8*1024*1024;
    while (remaining>0) {
        int n=await source.ReadAsync(block,ct);
        if(n==0) return;
        // Console output is untrusted. Strip terminal escape and control bytes.
        for (int i = 0; i < n; i++)
            if (block[i] < 32 && block[i] is not (9 or 10 or 13)) block[i] = 63;
        await output.WriteAsync(block.AsMemory(0,n),ct);
        remaining-=n;
    }
    throw new InvalidDataException("Worker output limit reached");
}
record Reply(int status,string body);
sealed class FramedReader(Stream stream) {
    readonly byte[] buffer = new byte[8192];
    int start, end;
    public async Task<string> Read(CancellationToken ct) {
        using var line = new MemoryStream();
        while (line.Length < 24*1024*1024) {
            if(start==end) {
                start=0; end=await stream.ReadAsync(buffer,ct);
                if(end==0) throw new EndOfStreamException("Worker stopped before sending a reply");
            }
            int stop=Array.IndexOf(buffer,(byte)10,start,end-start);
            int until=stop<0 ? end : stop;
            line.Write(buffer,start,until-start);
            start=until;
            if(stop>=0){ start++; return Encoding.UTF8.GetString(line.GetBuffer(),0,(int)line.Length); }
        }
        throw new InvalidDataException("Reply exceeds limit");
    }
}
// R's Windows loader expands every component with GetLongPathNameW. A temporary
// DOS alias lets it see only its own installation, without access to parent directories.
sealed class RDrive : IDisposable {
    private const uint RawSilent = 1 | 8;
    private readonly string path;
    private readonly bool created;
    public string Name { get; }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode, SetLastError=true)]
    private static extern bool DefineDosDevice(uint flags, string name, string target);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode, SetLastError=true)]
    private static extern uint QueryDosDevice(string name, StringBuilder target, int size);

    public RDrive(string root) {
        path = @"\??\" + Path.Combine(root,"R");
        var buffer = new StringBuilder(4096);
        for(char c='Z'; c>='D'; c--) {
            string drive = c+":";
            buffer.Clear();
            if(QueryDosDevice(drive,buffer,buffer.Capacity)!=0) {
                if(buffer.ToString()==path) { Name=drive; return; }
                continue;
            }
            if(System.Runtime.InteropServices.Marshal.GetLastWin32Error()!=2) continue;
            if(!DefineDosDevice(RawSilent,drive,path)) continue;
            Name=drive;
            created=true;
            return;
        }
        throw new InvalidOperationException("No free session drive for isolated R");
    }
    public void Dispose() {
        if (created) DefineDosDevice(RawSilent|2|4,Name,path);
    }
}
