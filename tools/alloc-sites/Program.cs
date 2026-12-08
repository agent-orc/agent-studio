// Allocation sites of an API trace (AGT-4797, docs/operations/api-memory.md).
//
// Reads a .nettrace recorded with `dotnet-trace collect --clrevents gc
// --clreventlevel verbose` and groups the bytes of the GC AllocationTick events
// (one event per about 100 KB allocated, with its stack) by the first frame in
// an application namespace. The shares are of the sampled bytes, so they
// estimate where the allocation rate comes from.
//
// Usage: dotnet run --project tools/alloc-sites -- <trace.nettrace> [namespace-prefix] [top]
//        defaults: prefix "AgentStudio.", top 25
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

if (args.Length < 1 || !File.Exists(args[0]))
{
    Console.Error.WriteLine("usage: alloc-sites <trace.nettrace> [namespace-prefix] [top]");
    return 2;
}
var prefix = args.Length > 1 ? args[1] : "AgentStudio.";
var top = args.Length > 2 ? int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 25;

using var log = new TraceLog(TraceLog.CreateFromEventPipeDataFile(args[0]));
var bySite = new Dictionary<string, (long Bytes, long Large)>(StringComparer.Ordinal);
long total = 0, large = 0;
foreach (var data in log.Events)
{
    if (data is not GCAllocationTickTraceData tick) continue;
    var bytes = tick.AllocationAmount64;
    var isLarge = tick.AllocationKind == GCAllocationKind.Large;
    total += bytes;
    if (isLarge) large += bytes;
    var site = FirstApplicationFrame(tick, prefix);
    var current = bySite.GetValueOrDefault(site);
    bySite[site] = (current.Bytes + bytes, current.Large + (isLarge ? bytes : 0));
}

var seconds = (log.SessionEndTime - log.SessionStartTime).TotalSeconds;
Console.WriteLine($"sampled {total / 1048576.0:F0} MiB in {seconds:F1} s, large objects {Percent(large, total):F1} %");
Console.WriteLine("share %      MiB  large %  first application frame");
foreach (var (site, value) in bySite.OrderByDescending(item => item.Value.Bytes).Take(top))
    Console.WriteLine($"{Percent(value.Bytes, total),7:F1}  {value.Bytes / 1048576.0,7:F0}  {Percent(value.Large, value.Bytes),7:F1}  {site}");
return 0;

static double Percent(long part, long whole) => whole <= 0 ? 0 : 100.0 * part / whole;

static string FirstApplicationFrame(GCAllocationTickTraceData tick, string prefix)
{
    for (var frame = tick.CallStack(); frame is not null; frame = frame.Caller)
    {
        var method = frame.CodeAddress.FullMethodName;
        if (string.IsNullOrEmpty(method) || !method.StartsWith(prefix, StringComparison.Ordinal)) continue;
        var arguments = method.IndexOf('(');
        return arguments > 0 ? method[..arguments] : method;
    }
    return "(no application frame)";
}
