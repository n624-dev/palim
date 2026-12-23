using Microsoft.UI.Xaml;

namespace Palim.App;

public partial class App : Application
{
    public MainWindow? Window { get; private set; }
    private readonly bool background;
    public App(bool background) { this.background = background; InitializeComponent(); }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Window = new MainWindow();
        _ = Window.StartAsync(background);
    }
}
