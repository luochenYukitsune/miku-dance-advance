using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace Mda.App;

public sealed partial class App : Avalonia.Application
{
    private readonly EditorStartupConfiguration? startupConfiguration;
    public App() { }
    internal App(EditorStartupConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        configuration.Validate();
        startupConfiguration = configuration;
    }
    public override void Initialize() => AvaloniaXamlLoader.Load(this);
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            EditorStartupApplication.Start(desktop, startupConfiguration);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
