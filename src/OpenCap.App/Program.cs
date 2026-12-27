using AwA.Arc;
using AwAUI.Desktop;
using AwAUI.Media.Desktop;
using AwAUI.Platform;
using AwAUI.UI;
using OpenCap.App.Shell;
using OpenCap.Core.Simple;

namespace OpenCap.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        AppSettings settings = AppSettings.Load();
        AwAppBuilder builder = AwAppBuilder.Create()
            .UseGpuRenderer()
            .UseAppId("org.opencap.OpenCap")
            .UseMedia()
            .UseArcTheme(t => AppThemeController.ConfigureStartup(t, settings.Theme, settings.UiDensity, settings.MotionLevel))
            .ConfigureHost((host, _) =>
            {
                UiDispatcher.Attach(host.Dispatcher);
                AppHost.Attach(host);
            });
#if DEBUG
        builder = builder.UseDevToolsPanel();
#endif
        return builder.Run<OpenCapApp>(args);
    }
}

public sealed class OpenCapApp : Application
{
    private AppState? _state;

    public override void Initialize()
    {
        ArcTheme.Register();
        ArcControls.Register();
        ArcExtrasControls.Register();
        ArcBundleControls.Register();
        _state = new AppState();
    }

    protected override void ConfigureMainWindow(WindowOptions options)
    {
        options.Title = "OpenCap · 本地会议录制与纪要工作台";
        options.Size = new AwAUI.Size(1360, 860);
        options.MinWidth = 920;
        options.MinHeight = 640;
        options.Icon = AppIconHelper.IdleBitmap;
        options.AppId = "org.opencap.OpenCap";
    }

    protected override Node CreateMainView()
    {
        AppState state = _state!;
        AppThemeController.Apply(state.Settings.Theme, state.Settings.UiDensity, state.Settings.MotionLevel);
        state.AttachPlatformIfReady();
        return new StudioShell { State = state };
    }

    public override void OnExit(int exitCode)
    {
        _state?.Dispose();
        _state = null;
        base.OnExit(exitCode);
    }
}
