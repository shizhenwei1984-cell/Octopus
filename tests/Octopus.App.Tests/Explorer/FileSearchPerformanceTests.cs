using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Octopus.App.Composition;
using Octopus.App.Explorer.Search;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests.Explorer;

public sealed class FileSearchPerformanceTests
{
    [AvaloniaFact]
    public async Task Full_text_search_from_input_to_render()
    {
        if (Environment.GetEnvironmentVariable("OCTOPUS_SEARCH_BENCHMARK_ROOT") is not { Length: > 0 } root) return;
        Assert.True(Directory.Exists(root));
        var output = Environment.GetEnvironmentVariable("OCTOPUS_SEARCH_BENCHMARK_OUTPUT");
        Assert.False(string.IsNullOrWhiteSpace(output));
        var cancellationToken = TestContext.Current.CancellationToken;
        var model = AppHost.Get<FileSearchViewModel>();
        model.ModeKey = "content";
        model.SetRoot(root);
        var controls = new SearchControlsView { DataContext = model };
        var results = new SearchResultsView { DataContext = model };
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Children = { controls, results } };
        Grid.SetRow(results, 1);
        var window = new Window { Width = 380, Height = 580, Content = grid };
        window.Show();
        try
        {
            window.UpdateLayout();
            var input = Assert.Single(controls.GetVisualDescendants().OfType<SearchField>());
            var list = Assert.Single(results.GetVisualDescendants().OfType<ListBox>());
            Assert.True(input.Focus());
            var samples = new List<Sample>();
            samples.Add(await MeasureAsync("cold", "TryStartNoGCRegion", cancellationToken));

            // Let background indexing finish on the large checkout before measuring repeated searches.
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            string[] queries =
            [
                "GetRequiredCustomModifiers", "GCHeapHardLimit", "Vector128.Create", "NamespaceHandling",
                "SocketsHttpHandler", "CancellationTokenSource", "using System;", "GetHeapLimitForRuntime",
            ];
            foreach (var query in queries)
            {
                await MeasureAsync("warmup", query, cancellationToken);
            }
            for (var round = 0; round < 6; round++)
            {
                for (var i = 0; i < queries.Length; i++)
                {
                    samples.Add(await MeasureAsync("warm", queries[(i + round) % queries.Length], cancellationToken));
                }
            }
            samples.Add(await MeasureAsync("short", "jit", cancellationToken));
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(samples), cancellationToken);

            async Task<Sample> MeasureAsync(string phase, string query, CancellationToken token)
            {
                var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnChanged(object? sender, PropertyChangedEventArgs e)
                {
                    if (e.PropertyName == nameof(model.IsSearching) && !model.IsSearching && model.Query == query)
                    {
                        completed.TrySetResult();
                    }
                }

                input.SelectAll();
                model.PropertyChanged += OnChanged;
                try
                {
                    var started = Stopwatch.GetTimestamp();
                    window.KeyTextInput(query);
                    await completed.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
                    using var frame = window.CaptureRenderedFrame();
                    var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    Assert.NotNull(frame);
                    Assert.Null(model.SearchError);
                    Assert.Equal(model.Results.Count, list.Items.Count);
                    var rows = model.Results.Select(row => new
                    {
                        row.Kind,
                        Path = Path.GetRelativePath(root, row.Path),
                        row.Line,
                        row.Column,
                        row.MatchLength,
                        row.Title,
                        row.MatchCount,
                    });
                    var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(rows)));
                    return new Sample(phase, query, elapsed, model.MatchCount, model.MatchedFileCount, model.IsTruncated, hash);
                }
                finally
                {
                    model.PropertyChanged -= OnChanged;
                }
            }
        }
        finally
        {
            window.Close();
        }
    }

    private sealed record Sample(string Phase, string Query, double Milliseconds, int Matches, int Files, bool Truncated, string ResultSha256);
}
