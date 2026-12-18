using System.IO;

// Each test executable and the relays it starts share one private profile.
// Never take the operator's mailbox lock or register a fixture against their identity.
internal sealed class TestProfile : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("furtheragent-tests-");
    private readonly Dictionary<string, string?> previous = new();
    public string Path => root.FullName;

    public TestProfile()
    {
        Set("FURTHERAGENT_IDENTITY_FILE", null);
        Set("FURTHERAGENT_IDENTITY_DIR", "identities");
        Set("FURTHERAGENT_MAILBOX_ROOT", "mailboxes");
        Set("FURTHERAGENT_MAILBOX_ACCOUNT_DIR", "accounts");
        Set("FURTHERAGENT_LAN_TRUST_DIR", "lan");
        Set("FURTHERAGENT_FILES_ROOT", "files");
    }

    private void Set(string key, string? directory)
    {
        previous.Add(key, Environment.GetEnvironmentVariable(key));
        Environment.SetEnvironmentVariable(key, directory is null ? null : System.IO.Path.Combine(Path, directory));
    }

    public void Dispose()
    {
        foreach (var (key, value) in previous) Environment.SetEnvironmentVariable(key, value);
        root.Delete(recursive: true);
    }
}
