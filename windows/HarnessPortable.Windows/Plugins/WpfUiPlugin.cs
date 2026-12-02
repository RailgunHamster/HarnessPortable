namespace HarnessPortable.Windows.Plugins;

public static class WpfUiPlugin
{
    public static int Run()
    {
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
