// TEMPORARY (issue #242): measures the CreateDirectory race. Removed before merge.
// Part A races Directory.CreateDirectory against Directory.Delete on one folder and tallies every exception CreateDirectory
// throws, with what stood at the path just after. Part B repeats the racing put/delete contract's workload in process
// against FileSystemBlobStore and counts puts that threw or were lost. Exit 1 when Part B lost or failed any put.
using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Protostar.Registry.Api.Infrastructure;

var aSeconds = int.Parse(args[0]);
var bSeconds = int.Parse(args[1]);
var tally = new ConcurrentDictionary<string, int>();

var rawRoot = Path.Combine(Path.GetTempPath(), $"race-{Guid.NewGuid():N}");
Directory.CreateDirectory(rawRoot);
var folder = Path.Combine(rawRoot, "f");
var end = DateTime.UtcNow.AddSeconds(aSeconds);
long creates = 0;
Parallel.For(0, 8, _ =>
{
    while (DateTime.UtcNow < end)
    {
        Interlocked.Increment(ref creates);
        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception e)
        {
            var key = $"A CreateDirectory {e.GetType().Name} hresult={e.HResult} fileAtPathAfter={File.Exists(folder)} msg={e.Message.Replace(rawRoot, "<root>")}";
            tally.AddOrUpdate(key, 1, (_, n) => n + 1);
        }

        try
        {
            Directory.Delete(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
});
Console.WriteLine($"PROBE-A os={Environment.OSVersion.Platform} creates={creates}");

end = DateTime.UtcNow.AddSeconds(bSeconds);
int rounds = 0, failedRounds = 0, threw = 0, lost = 0;
while (DateTime.UtcNow < end)
{
    var root = Path.Combine(Path.GetTempPath(), $"race-store-{Guid.NewGuid():N}");
    var store = new FileSystemBlobStore(Options.Create(new ObjectStoreOptions { Provider = "filesystem", Root = root }));
    var keys = Enumerable.Range(0, 200).Select(i => $"churn/f/{i:D3}").ToList();
    var roundThrew = 0;
    await Parallel.ForEachAsync(keys, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (key, ct) =>
    {
        try
        {
            await store.PutAsync(key + "-gone", "x"u8.ToArray(), ct);
            await store.DeleteAsync(key + "-gone", ct);
            await store.PutAsync(key, System.Text.Encoding.UTF8.GetBytes(key), ct);
        }
        catch (Exception e)
        {
            Interlocked.Increment(ref roundThrew);
            var msg = e.Message.Replace(root, "<root>");
            msg = System.Text.RegularExpressions.Regex.Replace(msg, "[0-9a-f]{32}", "<guid>");
            msg = System.Text.RegularExpressions.Regex.Replace(msg, @"\.\d{3}", ".NNN");
            tally.AddOrUpdate($"B put {e.GetType().Name} hresult={e.HResult} msg={msg} at={e.StackTrace?.Split('\n').FirstOrDefault()?.Trim()}", 1, (_, n) => n + 1);
        }
    });

    var listed = new List<string>();
    string? token = null;
    do
    {
        var page = await store.ListPageAsync("churn/", token, CancellationToken.None);
        listed.AddRange(page.Blobs.Select(b => b.Key));
        token = page.ContinuationToken;
    } while (token is not null);
    var roundLost = keys.Except(listed).Count();

    rounds++;
    threw += roundThrew;
    lost += roundLost;
    if (roundThrew + roundLost > 0)
        failedRounds++;
    if (Directory.Exists(root))
        Directory.Delete(root, recursive: true);
}

foreach (var (key, count) in tally.OrderBy(t => t.Key))
    Console.WriteLine($"PROBE-TALLY {count} x {key}");
Console.WriteLine($"PROBE-B rounds={rounds} failedRounds={failedRounds} putsThrew={threw} putsLost={lost}");
return failedRounds == 0 ? 0 : 1;
