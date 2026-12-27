using FeatureFlow.Model;

namespace FeatureFlow.Library.Tests;

/// <summary>The API keeps opened libraries and reads them from every request at once, so a library's items may be read concurrently.</summary>
public class LibraryConcurrencyTests
{
    [Fact]
    public async Task Items_read_at_once_are_each_parsed_once()
    {
        for (var round = 0; round < 40; round++)
        {
            var library = Library.Open(Path.Combine(Repository.Root, "library", "std"), new DiagnosticBag())!;
            var types = library.Names("artifact_types").ToList();
            using var start = new Barrier(8);

            var read = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Factory.StartNew(() =>
            {
                start.SignalAndWait();
                return types.Select(library.ArtifactType).ToList();
            }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)));

            Assert.All(read, items => Assert.All(items.Zip(read[0]), pair =>
            {
                Assert.NotNull(pair.First);
                Assert.Same(pair.Second, pair.First);
            }));
        }
    }
}
