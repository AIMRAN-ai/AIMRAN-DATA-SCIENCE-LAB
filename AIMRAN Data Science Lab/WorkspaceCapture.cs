#if DEBUG && WINDOWS
using System.Text.Json;

namespace AIMRAN_Data_Science_Lab;

// Opt-in developer smoke test. No remote debugging port or OS display changes.
// Run the Debug exe from this project directory with --verify-workbench
// and a disposable WEBVIEW2_USER_DATA_FOLDER. Main workspace only.
internal static class WorkspaceCapture
{
    internal static async Task RunAsync(global::Microsoft.UI.Xaml.Controls.WebView2 view)
    {
        if (!Environment.GetCommandLineArgs().Contains("--verify-workbench") ||
            !File.Exists("AIMRAN Data Science Lab.csproj") ||
            !System.IO.Path.GetFileName(Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER") ?? "")
                .StartsWith("aimran-ide-windows-", StringComparison.Ordinal)) return;

        var access = Environment.GetCommandLineArgs().Contains("--verify-access");
        var output = System.IO.Path.GetFullPath(System.IO.Path.Combine("..", "UI-Screenshots", access ? "Accounts" : "NewIDE"));
        Directory.CreateDirectory(output);
        var report = System.IO.Path.Combine(output, "Windows-verification.log");
        File.WriteAllText(report, "WebView2 started\n");
        void Log(string value) => File.AppendAllText(report, value + "\n");
        try
        {
            await view.EnsureCoreWebView2Async();
            var core = view.CoreWebView2;
            async Task<string> Js(string script) => await core.ExecuteScriptAsync(script);
            async Task Metrics(int width, int height, int scale) =>
                await core.CallDevToolsProtocolMethodAsync("Emulation.setDeviceMetricsOverride",
                    JsonSerializer.Serialize(new { width, height, deviceScaleFactor = scale, mobile = false }));
            async Task Capture(string name, int width, int height, double scale)
            {
                var result = await core.CallDevToolsProtocolMethodAsync("Page.captureScreenshot",
                    JsonSerializer.Serialize(new { format="png",fromSurface=true,captureBeyondViewport=true,
                        clip=new {x=0,y=0,width,height,scale} }));
                using var json=JsonDocument.Parse(result);
                var bytes=json.RootElement.GetProperty("data").GetBytesFromBase64();
                await File.WriteAllBytesAsync(System.IO.Path.Combine(output,name+".png"), bytes);
                Log(name+" "+System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16,4))+
                    "x"+System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20,4)));
            }
            for(int i=0;i<240;i++)
            {
                if(await Js("!!document.querySelector('.ide-pane')")=="true")break;
                if(i%20==0) Log(await Js("document.body?.innerText.slice(0,160)"));
                await Task.Delay(500);
            }
            if(await Js("!!document.querySelector('.ide-pane')")!="true")throw new InvalidOperationException("No workspace appeared.");
            if(access)
            {
                await Metrics(1560,930,1);
                foreach(var (route,selector,label) in new[]{("ai-engine",".runtime-row","Runtimes"),("signup",".account-form","Registration"),("login",".account-form","Login")})
                {
                    await Js($"(()=>{{const a=document.createElement('a');a.href='{route}';document.body.append(a);a.click();a.remove()}})()");
                    var condition=$"location.pathname.endsWith('/{route}') && !!document.querySelector('{selector}')";
                    for(var i=0;i<90 && await Js(condition)!="true";i++)await Task.Delay(500);
                    if(await Js(condition)!="true")throw new InvalidOperationException("Navigation failed for "+route);
                    await Task.Delay(800);
                    Log(await Js("[location.pathname,document.querySelectorAll('.runtime-state[data-ok=yes]').length,document.querySelectorAll('.account-form input').length,!!document.getElementById('blazor-error-ui')?.getClientRects().length]"));
                    await Capture("Windows-"+label,1560,930,1);
                }
                await core.CallDevToolsProtocolMethodAsync("Emulation.clearDeviceMetricsOverride","{}");
                Log("Finished");
                return;
            }
            string[] themes=["Graphite","Navy","Slate"];
            for(int t=0;t<themes.Length;t++)
            {
                await Js($"document.querySelector('.ide-menu [data-cmd=theme]').click();document.querySelectorAll('[data-theme-choice]')[{t}].click()");
                foreach(var (label,w,h,dpi) in new[]{("HD",1366,768,1),("FHD",1920,1080,1),("4K",1920,1080,2),("8K",1920,1080,4)})
                {
                    await Metrics(w,h,dpi);
                    await Task.Delay(650);
                    Log(await Js("[innerWidth,innerHeight,devicePixelRatio,getComputedStyle(document.querySelector('.aim-ide')).getPropertyValue('--bg'),document.querySelectorAll('.ide-pane').length,!!document.getElementById('blazor-error-ui')?.getClientRects().length]"));
                    var name="Windows-"+themes[t]+"-"+label;
                    await Capture(name,w,h,1);
                    await Capture(name+"-preview",w,h,960.0/(dpi*w));
                }
            }
            await Js("document.querySelector('.ide-menu [data-cmd=theme]').click();document.querySelector('[data-theme-choice=\"0\"]').click()");
            await Metrics(1600,900,1);
            await Task.Delay(450);
            await Js("document.querySelector('.ide-toolbar [data-cmd=new]').click();const src=document.querySelector('.focused textarea');src.value='# Unsaved script'+String.fromCharCode(10)+'print(42)';src.dispatchEvent(new Event('input',{bubbles:true}))");
            await Js("document.querySelector('.project-tree [data-cmd=sample]').click()");
            await Task.Delay(1700);
            Log("CSV "+await Js("document.querySelector('.focused .doc-view').innerText.includes('184')"));
            await Capture("Windows-Transfer",1600,900,1);
            await Js("document.querySelector('.ide-toolbar [data-cmd=detach]').click()");
            for(int i=0;i<60;i++){
                await Task.Delay(500);
                if(await Js("!document.querySelector('.ide-tab[data-tab=sample-orders]')")=="true")break;
            }
            Log("Grid transferred "+await Js("!document.querySelector('.ide-tab[data-tab=sample-orders]')"));
            Log("Source preserved "+await Js("!!document.querySelector('.ide-pane textarea')?.value.includes('Unsaved script')"));
            Log("Window count "+Application.Current?.Windows.Count);
            Log("Message "+await Js("document.querySelector('.ide-toast')?.innerText"));
            var other=Application.Current?.Windows.FirstOrDefault(w=>w.Title=="AIMRAN • Detached workspace");
            if(other!=null) Application.Current!.CloseWindow(other);
            await Task.Delay(3500);
            Log("Grid and script after return "+await Js("!!document.querySelector('.focused .idg-root')&&!!document.querySelector('.ide-pane textarea')?.value.includes('Unsaved script')"));
            await core.CallDevToolsProtocolMethodAsync("Emulation.clearDeviceMetricsOverride","{}");
            Log("Finished");
        }
        catch(Exception e){Log(e.ToString());}
    }
}
#endif
