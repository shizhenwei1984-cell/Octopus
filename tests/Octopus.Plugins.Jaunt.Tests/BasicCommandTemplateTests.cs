using System.Text.Json;
using Xunit;

namespace Octopus.Plugins.Jaunt.Tests;

public sealed class BasicCommandTemplateTests
{
    [Fact]
    public async Task Stock_template_notification_matches_the_host_contract()
    {
        await using var harness = new Harness(captureNotifications: true);
        var source = TemplateDirectory();
        var target = Path.Combine(harness.BuiltinRoot, "acme.hello");
        Directory.CreateDirectory(target);
        File.Copy(Path.Combine(source, "plugin.json"), Path.Combine(target, "plugin.json"));
        File.Copy(Path.Combine(source, "main.js"), Path.Combine(target, "main.js"));
        var manager = await harness.StartAsync();

        await manager.ExecuteCommandAsync("acme.hello.run", cancellationToken: TestContext.Current.CancellationToken);

        var notification = Assert.Single(harness.Captured.Notifications, n => n.Method == "notifications.show");
        var title = notification.Args!["title"]!;
        Assert.Equal(JsonValueKind.String, title.GetValueKind());
        Assert.Equal("Hello from Octopus Plugin", title.GetValue<string>());
        Assert.Equal("Your Jaunt ES module plugin is running!", notification.Args["body"]?.GetValue<string>());
    }

    private static string TemplateDirectory([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(here)!,
            "..", "..", "src", "Octopus.App", "BuiltinSkills", "octopus-plugin", "templates", "basic-command"));
}
