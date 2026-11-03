using Jellyboost.Abstractions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Jellyboost.Integration.Tests;

/// <summary>The background tasks that read media files must leave archived files alone.</summary>
[Collection("Archive")]
public sealed class ArchiveTasksTests : ArchiveTestBase, IClassFixture<ArchiveFactory>
{
    private static readonly string[] TaskNames =
    [
        "ChapterImagesTask",
        "MediaSegmentExtractionTask",
        "TrickplayImagesTask",
        "TrickplayMoveImagesTask",
        "KeyframeExtractionScheduledTask",
        "SubtitleScheduledTask",
        "AudioNormalizationTask",
    ];

    public ArchiveTasksTests(ArchiveFactory factory, ITestOutputHelper output)
        : base(factory, output)
    {
    }

    [Fact]
    public async Task ScheduledTasks_NeverTouchArchivedFiles_AndDoActOnThemWithoutTheGate()
    {
        var lib = await AddLibraryAsync(
            "movies-tasks",
            CollectionTypeOptions.movies,
            o =>
            {
                o.EnableChapterImageExtraction = true;
                o.ExtractChapterImagesDuringLibraryScan = true;
                o.EnableTrickplayImageExtraction = true;
                o.ExtractTrickplayImagesDuringLibraryScan = true;
                o.SaveTrickplayWithMedia = false;
            },
            "Movie");
        var file = Fake(Path.Combine(lib, "Task Movie (2020)", "Task Movie (2020).mkv"), 5000);
        await ScanAsync();
        var movie = (Video)Library.FindByPath(file, false)!;
        await SeedStreamsAsync(movie);
        var row = await Archive.ArchiveFileAsync(new Jellyboost.Archive.ArchiveFileRequest(file, lib, [movie.Id]), CancellationToken.None);

        var tasks = _f.Services.GetRequiredService<ITaskManager>().ScheduledTasks.Select(w => w.ScheduledTask).Where(t => TaskNames.Contains(t.GetType().Name)).ToDictionary(t => t.GetType().Name);
        Assert.Equal(TaskNames.Length, tasks.Count);

        // 1. gate on: nothing touches LTS, nothing is probed or extracted
        using var atime = new AtimeWatch(row.LtsPath, _f.Lts);
        var gateOn = new Dictionary<string, int>();
        foreach (var name in TaskNames)
        {
            _f.Log.Reset();
            await tasks[name].ExecuteAsync(new Progress<double>(), CancellationToken.None);
            gateOn[name] = _f.Log.LtsHits.Count + _f.Log.EncoderCalls.Count;
            Assert.True(gateOn[name] == 0, $"{name} touched the archive: {string.Join(", ", _f.Log.LtsHits.Concat(_f.Log.EncoderCalls))}");
        }

        atime.AssertUntouched();
        Assert.Equal(row.LtsPath, Library.GetItemById(movie.Id)!.Path);

        // 2. control: the very same tasks with the gate off do act on this item (so the zero above is the gate, not the setup)
        var saved = ArchiveGate.Current;
        ArchiveGate.Current = NullArchiveInventory.Instance;
        var gateOff = new Dictionary<string, int>();
        try
        {
            foreach (var name in TaskNames)
            {
                _f.Log.Reset();
                try
                {
                    await tasks[name].ExecuteAsync(new Progress<double>(), CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _out.WriteLine($"{name} threw without the gate: {ex.GetType().Name}");
                }

                gateOff[name] = _f.Log.LtsHits.Count + _f.Log.EncoderCalls.Count;
            }
        }
        finally
        {
            ArchiveGate.Current = saved;
        }

        _out.WriteLine("activity on the archived item, gate on  : " + string.Join(", ", gateOn.Select(kv => $"{kv.Key}={kv.Value}")));
        _out.WriteLine("activity on the archived item, gate off : " + string.Join(", ", gateOff.Select(kv => $"{kv.Key}={kv.Value}")));
        Assert.True(gateOff.Values.Sum() > 0, "control: without the gate at least one task must act on the archived item");
    }
}
