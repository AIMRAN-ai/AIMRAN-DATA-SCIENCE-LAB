namespace AIMRAN_Data_Science_Lab
{
    public partial class App : Application, AIMRAN_Data_Science_Lab.Services.IWorkspaceWindows
    {
        // Access only on the MAUI thread, including callbacks from WebView2.
        private readonly Dictionary<string, Window> _detached = new(StringComparer.Ordinal);
        private bool _exiting;

        public App()
        {
            InitializeComponent();
        }

        protected override Window CreateWindow(IActivationState? activationState)
        {
            var window = new Window(new MainPage()) { Title = "AIMRAN Data Science Lab" };

#if WINDOWS
            // The main workspace owns recovery and job routing. Keep it alive
            // until users have returned the detached groups.
            window.Created += (_, _) =>
            {
                if (window.Handler?.PlatformView is not Microsoft.UI.Xaml.Window native) return;
                bool showingNotice = false;
                native.AppWindow.Closing += async (_, args) =>
                {
                    if (_detached.Count == 0) return;
                    args.Cancel = true;
                    if (showingNotice || window.Page is not { } page) return;
                    showingNotice = true;
                    try
                    {
                        await page.DisplayAlertAsync("Detached workspace",
                            "Return the detached documents to this window before exiting AIMRAN. " +
                            "You can also close each detached window to return its tabs.", "OK");
                    }
                    finally { showingNotice = false; }
                };
            };
#endif
            window.Destroying += (_, _) =>
            {
                if (_exiting) return;
                _exiting = true;
                _ = AppLifecycleManager.ShutdownAsync();
            };

            return window;
        }

        private static bool ValidToken(string token) =>
            token is { Length: >= 16 and <= 100 } &&
            token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

        public Task<bool> OpenAsync(string token) => MainThread.InvokeOnMainThreadAsync(() =>
        {
            if (_exiting || !ValidToken(token) || _detached.ContainsKey(token)) return false;
            try
            {
                var child = new Window(new MainPage(token))
                {
                    Title = "AIMRAN • Detached workspace",
                    Width = 1080, Height = 720,
                    MinimumWidth = 420, MinimumHeight = 320
                };
                _detached.Add(token, child);
                child.Destroying += (_, _) => _detached.Remove(token);
                OpenWindow(child);
                return true;
            }
            catch (Exception error)
            {
                _detached.Remove(token);
                System.Diagnostics.Debug.WriteLine($"Workspace window failed to open: {error.Message}");
                return false;
            }
        });

        public Task<bool> IsOpenAsync(string token) => MainThread.InvokeOnMainThreadAsync(
            () => ValidToken(token) && _detached.ContainsKey(token));

        public Task<bool> CloseAsync(string token) => MainThread.InvokeOnMainThreadAsync(() =>
        {
            if (!ValidToken(token) || !_detached.TryGetValue(token, out var child)) return false;
            CloseWindow(child);
            return true;
        });
    }
}
