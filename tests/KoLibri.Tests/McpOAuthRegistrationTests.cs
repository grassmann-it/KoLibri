using System.Text.Json;
using KolLibri.Mcp;
using KoLibri.Safety.Access;
using Xunit;

namespace KoLibri.Tests;

public sealed class McpOAuthRegistrationTests
{
    [Fact]
    public async Task Registrations_merge_across_hosts_and_leave_unreadable_files_untouched()
    {
        var directory = Directory.CreateTempSubdirectory("mcp-oauth-registration-");
        try
        {
            var path = Path.Combine(directory.FullName, "clients.json");
            var grants = new GrantStore(Path.Combine(directory.FullName, "grants.json"));
            var first = new McpOAuthServer(grants, path);
            var second = new McpOAuthServer(grants, path);
            string[] redirects = ["http://127.0.0.1/callback"];
            var registered = await Task.WhenAll(
                Task.Run(() => first.Register("First", redirects)!),
                Task.Run(() => second.Register("Second", redirects)!));

            Assert.Equal("Second", first.FindClient(registered[1].ClientId)?.ClientName);
            Assert.Equal("First", second.FindClient(registered[0].ClientId)?.ClientName);
            var saved = File.ReadAllText(path);
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.ThrowsAny<IOException>(() => first.Register("Blocked", redirects));
            Assert.Equal(saved, File.ReadAllText(path));

            foreach (var invalid in new[] { "{broken", "null", "[{}]" })
            {
                File.WriteAllText(path, invalid);
                Assert.Throws<JsonException>(() => new McpOAuthServer(grants, path));
                Assert.Throws<JsonException>(() => second.Register("Blocked", redirects));
                Assert.Equal(invalid, File.ReadAllText(path));
            }
        }
        finally { directory.Delete(recursive: true); }
    }
}
