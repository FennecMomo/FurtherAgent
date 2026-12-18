namespace FurtherAgent.Core;

public static class RelayEndpoint
{
    public const string Address = "https://furtheragent.fennecmomo.top";
    public const string LegacyAddress = "http://175.24.131.154:47320";

    private static readonly string normalizedAddress = new Uri(Address).AbsoluteUri;
    private static readonly string normalizedLegacyAddress = new Uri(LegacyAddress).AbsoluteUri;

    public static bool IsBuiltIn(string address) => Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
        (uri.AbsoluteUri == normalizedAddress || uri.AbsoluteUri == normalizedLegacyAddress);

    // Network routing and local identity are deliberately independent. A saved
    // fixed-IP profile must use TLS without changing its keys or trust records.
    internal static Uri Transport(Uri configured) =>
        IsBuiltIn(configured.AbsoluteUri) ? new Uri(normalizedAddress) : configured;
    internal static string Identity(Uri configured) =>
        IsBuiltIn(configured.AbsoluteUri) ? normalizedLegacyAddress : configured.AbsoluteUri;
}
