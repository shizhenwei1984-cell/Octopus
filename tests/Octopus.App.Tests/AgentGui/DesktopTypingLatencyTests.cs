using System.Text.Json;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

public sealed class DesktopTypingLatencyTests
{
    // The headless renderer has no presentation timestamp. Replay raw native A8 runs
    // (one JSON file per run, separated by Path.PathSeparator) without trusting summaries.
    [Fact]
    public void Five_streams_keep_native_key_to_pixel_p95_within_40_ms()
    {
        var paths = Environment.GetEnvironmentVariable("OCTOPUS_DESKTOP_A8_RESULTS");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(paths), "Requires native desktop A8 captures.");
        var delays = new List<double>();
        foreach (var path in paths.Split(Path.PathSeparator))
        {
            using var data = JsonDocument.Parse(File.ReadAllBytes(path));
            var run = data.RootElement;
            Assert.Equal("a8", run.GetProperty("mode").GetString());
            Assert.Equal("Avalonia.Native.WindowImpl", run.GetProperty("platformName").GetString());
            Assert.Equal(250, run.GetProperty("intervalMs").GetInt32());
            Assert.Equal(5, run.GetProperty("streamCount").GetInt32());
            Assert.True(run.GetProperty("allStreamsArrived").GetBoolean());
            Assert.True(run.GetProperty("finalTextOk").GetBoolean());
            Assert.Equal(0, run.GetProperty("errors").GetInt32());
            Assert.Equal(0, run.GetProperty("missed").GetInt32());
            var streams = run.GetProperty("streamChecks");
            Assert.Equal(5, streams.GetArrayLength());
            foreach (var stream in streams.EnumerateArray())
            {
                Assert.Equal(4800, stream.GetProperty("receivedLen").GetInt32());
                Assert.True(stream.GetProperty("exactMatch").GetBoolean());
            }

            var samples = run.GetProperty("samples");
            Assert.Equal(60, samples.GetArrayLength());
            var probe = 0;
            foreach (var sample in samples.EnumerateArray())
            {
                Assert.Equal(probe++, sample.GetProperty("probe").GetInt32());
                Assert.True(sample.GetProperty("textOk").GetBoolean());
                Assert.True(sample.GetProperty("pixelOk").GetBoolean());
                Assert.True(sample.GetProperty("presenterVisible").GetBoolean());
                var delay = sample.GetProperty("pixelPtsMs").GetDouble();
                var commit = sample.GetProperty("textChangedMs").GetDouble();
                Assert.True(commit > 0 && commit <= delay && double.IsFinite(delay));
                delays.Add(delay);
            }
        }

        delays.Sort();
        var p95 = delays[(int)Math.Ceiling(delays.Count * 0.95) - 1];
        TestContext.Current.TestOutputHelper?.WriteLine($"Native key-to-pixel P95 over {delays.Count} probes = {p95:F2} ms");
        Assert.True(p95 <= 40, $"Native key-to-pixel P95 was {p95:F2} ms over {delays.Count} probes. Budget is 40 ms.");
    }
}
