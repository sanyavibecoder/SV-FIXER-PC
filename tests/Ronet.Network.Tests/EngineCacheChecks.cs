using System.Security.AccessControl;
using Ronet.Network;

internal static class EngineCacheChecks
{
    internal static void CheckIdentityAndAccess()
    {
        var files = new Dictionary<string, string> { ["payload.bin"] = "0123", ["winws.exe"] = "4567" };
        var reordered = new Dictionary<string, string> { ["WINWS.EXE"] = "4567", ["payload.bin"] = "0123" };
        string versionKey = EnginePackage.ManifestHash("1", files);
        Check(versionKey == EnginePackage.ManifestHash("1", reordered), "cache key depends on manifest order or path case");
        Check(versionKey != EnginePackage.ManifestHash("2", files), "cache key does not include the engine version");
        files["payload.bin"] = "89AB";
        Check(versionKey != EnginePackage.ManifestHash("1", files), "a payload change did not invalidate the cache key");
        Check(EnginePackage.IsCacheDirectoryName("package-" + versionKey), "cleanup would miss current packages");
        Check(EnginePackage.IsCacheDirectoryName("staging-" + Guid.NewGuid().ToString("N")), "cleanup would miss abandoned staging");
        Check(EnginePackage.IsCacheDirectoryName("retired-" + Guid.NewGuid().ToString("N")), "cleanup would miss retired packages");
        foreach (string name in new[] { "other", "cache.lock", "package-..", "staging-..", "retired-.." })
            Check(!EnginePackage.IsCacheDirectoryName(name), $"cleanup selected unrelated entry {name}");

        Check(Allows("O:BAG:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)", privateObject: true), "protected cache ACL was refused");
        Check(!Allows("O:BUG:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)", privateObject: true), "untrusted cache owner was accepted");
        Check(!Allows("O:BAG:BAD:(A;;FA;;;BA)", privateObject: true), "cache accepted inherited permissions");
        Check(!Allows("O:BAG:BAD:P(A;;FA;;;BA)(A;;GR;;;BU)", privateObject: true), "cache accepted a non-admin ACE");
        Check(Allows("O:SYG:SYD:P(A;;FA;;;SY)(A;;GRGX;;;BU)(A;OICIIO;FA;;;CO)", privateObject: false),
            "system parent with read access and inherit-only creator ACL was refused");
        Check(!Allows("O:SYG:SYD:P(A;;FA;;;SY)(A;;LC;;;AU)", privateObject: false), "writable parent was accepted");
        Check(Allows("O:SYG:SYD:P(A;;FA;;;SY)(A;;LC;;;AU)", privateObject: false, addChildren: true),
            "system temp ACL with create-directory only was refused");
        Check(!Allows("O:SYG:SYD:P(A;;FA;;;SY)(A;;0x40;;;AU)", privateObject: false, addChildren: true),
            "parent with delete-child rights was accepted");
        Check(!Allows("O:SYG:SYD:P(A;;FA;;;SY)(A;;GW;;;AU)", privateObject: false, addChildren: true),
            "parent with generic write rights was accepted");

    }

    internal static async Task RunAsync(string bundled)
    {
        CheckIdentityAndAccess();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await EnginePackage.VerifyBundledAsync(Path.GetFullPath(bundled), timeout.Token);
        Console.WriteLine("Engine cache identity, ACL, cleanup scope, and bundled package checks passed.");
    }

    private static bool Allows(string sddl, bool privateObject, bool addChildren = false) =>
        EnginePackage.HasTrustedAccess(new RawSecurityDescriptor(sddl), privateObject, addChildren);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
