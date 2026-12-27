using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Options;
using AimranDataScienceLab.Gateway.Configuration;

namespace AIMRAN_Data_Science_Lab.Services;

public record RuntimeReading(string Name, string State, long Milliseconds, int Port, string Detail);

/// One bounded set of loopback probes per host, shared by all open windows.
public sealed class RuntimeMonitor(IOptions<GatewayOptions> settings) : IDisposable
{
    private readonly HttpClient _client = new(new HttpClientHandler { AllowAutoRedirect=false, UseProxy=false, UseCookies=false })
        { Timeout=TimeSpan.FromSeconds(4), MaxResponseContentBufferSize=65536 };
    private readonly object _gate=new();
    private Task<RuntimeReading[]>? _sample;
    private long _last;
    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Aimran Lab","Runtimes","engines");
    public static bool Isolated => File.Exists(Path.Combine(Root,".isolated"));
    public Task<RuntimeReading[]> ReadAsync()
    {
        lock(_gate){
            if(_sample is null || (_sample.IsCompleted && Environment.TickCount64-_last>=4000))
            {
                _last=Environment.TickCount64;
                _sample=CheckAsync();
            }
            return _sample;
        }
    }
    private async Task<RuntimeReading[]> CheckAsync(){
        var options=settings.Value;
        var api=Probe("FastAPI",options.PythonEngine.BaseUrl,options.PythonEngine.HealthEndpoint);
        var rust=Probe("Rust",options.RustEngine.BaseUrl,options.RustEngine.HealthEndpoint);
        var r=Probe("R",options.REngine.BaseUrl,options.REngine.HealthEndpoint);
        var status=await api;
        var python=status.State=="Ready"
            ?await Probe("Python",options.PythonEngine.BaseUrl,"/api/runtime/probe")
            :new RuntimeReading("Python","Waiting",0,status.Port,"Waiting for FastAPI");
        return [status,python,await rust,await r];
    }
    private async Task<RuntimeReading> Probe(string name,string address,string path){
        var watch=Stopwatch.StartNew();
        var port=0;
        RuntimeReading Result(string state,string detail)=>new(name,state,watch.ElapsedMilliseconds,port,detail);
        try{
            var endpoint=new Uri(new Uri(address),path);
            if(!endpoint.IsLoopback || endpoint.Scheme!="http")return Result("Unavailable","Local HTTP endpoints only");
            port=endpoint.Port;
            using var response=await _client.GetAsync("http://127.0.0.1:"+port+endpoint.PathAndQuery);
            if(!response.IsSuccessStatusCode)return Result("Unavailable","HTTP "+(int)response.StatusCode);
            using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root=json.RootElement;
            if(name=="Python"){
                if(root.GetProperty("engine").GetString()=="python"&&root.GetProperty("sum_squares").GetInt32()==14)
                    return Result("Ready","NumPy and pandas · 1² + 2² + 3² = 14");
            }
            else{
                var status=root.GetProperty("status");
                if(status.ValueKind==JsonValueKind.Array)status=status[0];
                var worker=root.GetProperty("engine");
                if(worker.ValueKind==JsonValueKind.Array)worker=worker[0];
                var label=worker.GetString()??"";
                if(status.GetString()=="healthy" && (name switch{
                    "FastAPI"=>label=="python-ai",
                    "Rust"=>label.Contains("rust",StringComparison.OrdinalIgnoreCase)||label.Contains("resource",StringComparison.OrdinalIgnoreCase),
                    "R"=>label.Contains("Plumber",StringComparison.OrdinalIgnoreCase)||label=="r",
                    _=>false
                }))return Result("Ready",label);
            }
            return Result("Unexpected","Unexpected response");
        }catch(TaskCanceledException){return Result("Timeout","No response in four seconds");}
        catch(HttpRequestException){return Result("Offline","Waiting for local service");}
        catch(Exception){return Result("Unexpected","Response did not match the expected service");}
    }
    public void Dispose()=>_client.Dispose();
}
