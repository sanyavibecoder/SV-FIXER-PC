using ronet111;

internal static class RobloxExtensionChecks
{
    internal static void Run()
    {
        string directory = Directory.CreateTempSubdirectory("ronet-roblox-profiles-").FullName;
        try
        {
            Check(RobloxExtension.FindProfileNames(directory).SequenceEqual(new[] { ("Default", "Основной профиль") }),
                "A browser with no profile directories must offer the first-run default.");
            foreach (string profile in new[] { "Default", "Profile 3", "Guest Profile", "System Profile", "Profile unused" })
                Directory.CreateDirectory(Path.Combine(directory, profile));
            string metadata = Path.Combine(directory, "Local State");
            File.WriteAllText(metadata, """
                {
                  "profile": {
                    "last_used": "Profile 3",
                    "info_cache": {
                      "Default": { "name": "Primary", "user_name": "ignored" },
                      "Profile 3": { "name": "Gaming" },
                      "Profile 4": { "name": "Removed profile" }
                    }
                  }
                }
                """);
            Check(RobloxExtension.FindProfileNames(directory).SequenceEqual(new[] {
                ("Profile 3", "Gaming (Profile 3)"), ("Default", "Primary (Default)")
            }), "Only existing normal profiles should appear, with display names and the last-used profile first.");

            File.WriteAllText(metadata, "{ truncated metadata");
            Check(RobloxExtension.FindProfileNames(directory).SequenceEqual(new[] {
                ("Default", "Default"), ("Profile 3", "Profile 3")
            }), "Unreadable metadata must fall back to valid directory names.");
            Check(RobloxExtension.GameAddress(142823291) ==
                "https://www.roblox.com/games/142823291?sv-fixer=best-latency", "The page URL must include the extension launch marker.");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
