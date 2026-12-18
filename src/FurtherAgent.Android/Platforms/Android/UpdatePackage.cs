using Android.Content.PM;
using FurtherAgent.Mobile;

namespace FurtherAgent.AndroidApp;

internal static class UpdatePackage
{
    // Android performs the definitive verification at install time. Check the
    // archive first so a mixed channel or development key gets a useful error.
    public static void Check(string path, AppUpdate update)
    {
        var context = global::Android.App.Application.Context;
        var manager = context.PackageManager ?? throw new IOException("无法读取系统安装信息。");
        var package = context.PackageName ?? throw new IOException("无法读取当前应用包名。");
#pragma warning disable CA1422 // API 26/27 use legacy signing and version fields.
        var flags = OperatingSystem.IsAndroidVersionAtLeast(28) ? PackageInfoFlags.SigningCertificates : PackageInfoFlags.Signatures;
        using var current = manager.GetPackageInfo(package, flags) ?? throw new IOException("无法读取已安装版本。");
        using var archive = manager.GetPackageArchiveInfo(path, flags) ?? throw new InvalidDataException("无法识别下载的 APK，请检查更新源。");
        long code = OperatingSystem.IsAndroidVersionAtLeast(28) ? archive.LongVersionCode : archive.VersionCode;
        static string[] Signers(PackageInfo info)
        {
            var signers = OperatingSystem.IsAndroidVersionAtLeast(28) ? info.SigningInfo?.GetApkContentsSigners() : info.Signatures;
            return signers?.Select(s => s.ToCharsString() ?? "").ToArray() ?? [];
        }
#pragma warning restore CA1422
        update.ValidatePackage(package, archive.PackageName, code, archive.VersionName, Signers(current), Signers(archive));
    }
}
