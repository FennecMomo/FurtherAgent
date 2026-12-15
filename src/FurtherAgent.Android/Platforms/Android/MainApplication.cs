using Android.App;
using Android.Runtime;

namespace FurtherAgent.AndroidApp;

#if FURTHER_LITE
[Application(Icon = "@mipmap/liteicon")]
#else
[Application]
#endif
public class MainApplication(nint handle, JniHandleOwnership ownership) : MauiApplication(handle, ownership)
{
    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();
}
