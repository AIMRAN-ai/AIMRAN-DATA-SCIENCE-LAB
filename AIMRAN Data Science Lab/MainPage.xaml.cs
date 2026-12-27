namespace AIMRAN_Data_Science_Lab
{
    public partial class MainPage : ContentPage
    {
        public MainPage()
        {
            InitializeComponent();
#if DEBUG && WINDOWS
            blazorWebView.BlazorWebViewInitialized += (_, args) =>
            {
                if (blazorWebView.StartPath?.Contains("#float=") != true)
                    _ = WorkspaceCapture.RunAsync(args.WebView);
            };
#endif
        }

        internal MainPage(string workspaceToken) : this()
        {
            // The same app origin and WebView profile allow BroadcastChannel
            // messaging. Only the random channel id belongs in the URL.
            blazorWebView.StartPath = "/#float=" + workspaceToken;
        }
    }
}
