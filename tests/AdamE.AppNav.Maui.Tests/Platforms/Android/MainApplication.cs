#if ANDROID
using Android.App;
using Android.Runtime;
using Microsoft.Maui;
using Microsoft.Maui.Hosting;

// DeviceRunners streams results to the host over TCP, including in Release builds.
[assembly: UsesPermission(Android.Manifest.Permission.Internet)]

namespace AdamE.AppNav.Maui.Tests;

[Application]
public sealed class MainApplication : MauiApplication
{
    public MainApplication(IntPtr handle, JniHandleOwnership ownership)
        : base(handle, ownership)
    {
    }

    protected override MauiApp CreateMauiApp()
    {
        return Android.App.Application.ProcessName?.EndsWith(":recreation", StringComparison.Ordinal) == true
            ? RecreationCheckApp.Build()
            : MauiProgram.CreateMauiApp();
    }
}
#endif
