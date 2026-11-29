using Newtonsoft.Json.Linq;
using Stylelabs.M.Framework.Essentials.LoadConfigurations;
using Stylelabs.M.Framework.Essentials.LoadOptions;
using Stylelabs.M.Sdk.Contracts.Base;
using Stylelabs.M.Sdk.WebClient;

namespace ContentHub.RenditionsTool;

/// <summary>
/// Starts "Refresh renditions" mass edit jobs, in small paced batches. Two ways to say what to refresh:
///   --report=&lt;csv&gt;   the find report: each asset gets only its own failed/pending renditions,
///                     and assets with an empty or missing file are skipped (a refresh cannot fix them).
///   --ids=&lt;file&gt;     a plain ID list: every asset gets the renditions named in --renditions.
/// The job JSON is the format Content Hub uses internally for mass edits (not a documented public API):
/// try it on a sandbox first and re-check it after Content Hub upgrades.
/// </summary>
public sealed class RefreshCommand
{
    public required IWebMClient Client { get; init; }
    public string? ReportFile { get; init; }
    public string? IdsFile { get; init; }
    public string[] Renditions { get; init; } = [];
    public required string OutputDirectory { get; init; }
    public int BatchSize { get; init; } = 50;
    public int DelaySeconds { get; init; } = 120;
    public bool FailedOnly { get; init; }
    public bool WhatIf { get; init; }

    private sealed record WorkGroup(string[] Renditions, List<long> AssetIds);

    public async Task<int> RunAsync()
    {
        var groups = ReportFile != null ? LoadFromReport(ReportFile) : LoadFromIds();
        if (groups == null) return 1;

        var total = groups.Sum(g => g.AssetIds.Count);
        if (total == 0)
        {
            Log.Warn("Nothing to refresh.");
            return 0;
        }

        var size = Math.Clamp(BatchSize, 1, 50);
        var jobs = groups
            .SelectMany(g => g.AssetIds.Chunk(size).Select(chunk => (g.Renditions, Ids: chunk)))
            .ToList();

        Log.Info($"{total} assets in {groups.Count} rendition group(s), {jobs.Count} job(s) of up to {size}, {DelaySeconds}s apart{(FailedOnly ? ", failed only" : "")}.");

        Directory.CreateDirectory(OutputDirectory);
        var reportPath = Path.Combine(OutputDirectory, $"refresh-renditions_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
        var report = new List<string> { "Job,JobId,Renditions,AssetCount,AssetIds,Result" };

        for (var i = 0; i < jobs.Count; i++)
        {
            var (renditions, ids) = jobs[i];
            var label = $"Job {i + 1}/{jobs.Count}";
            var names = string.Join(";", renditions);
            var idList = string.Join(";", ids);

            if (WhatIf)
            {
                Log.Info($"{label}: would refresh [{string.Join(", ", renditions)}] on {ids.Length} assets (what-if, nothing created).");
                report.Add($"{i + 1},,{Csv.Quote(names)},{ids.Length},{Csv.Quote(idList)},what-if");
                continue;
            }

            try
            {
                var jobId = await CreateRefreshJobAsync(renditions, ids);
                Log.Ok($"{label}: job {jobId} started, [{string.Join(", ", renditions)}] on {ids.Length} assets.");
                report.Add($"{i + 1},{jobId},{Csv.Quote(names)},{ids.Length},{Csv.Quote(idList)},started");
            }
            catch (Exception ex)
            {
                var message = ex.GetBaseException().Message;
                Log.Error($"{label}: {message}");
                report.Add($"{i + 1},,{Csv.Quote(names)},{ids.Length},{Csv.Quote(idList)},{Csv.Quote("error: " + message)}");
            }

            if (i < jobs.Count - 1)
                await Task.Delay(TimeSpan.FromSeconds(DelaySeconds));
        }

        await File.WriteAllLinesAsync(reportPath, report);
        Log.Ok($"Report: {reportPath}");
        Log.Info("Watch the jobs under Manage > Jobs, then run 'find' again to see what is left.");
        return 0;
    }

    /// <summary>Plain ID list: one group, the renditions from --renditions.</summary>
    private List<WorkGroup>? LoadFromIds()
    {
        if (IdsFile == null || !File.Exists(IdsFile))
        {
            Log.Error($"IDs file not found: {IdsFile}");
            return null;
        }
        if (Renditions.Length == 0)
        {
            Log.Error("--ids needs --renditions=<names>.");
            return null;
        }

        var ids = File.ReadAllLines(IdsFile)
            .Select(l => l.Trim())
            .Where(l => long.TryParse(l, out _))
            .Select(long.Parse)
            .Distinct()
            .ToList();

        return [new WorkGroup(Renditions, ids)];
    }

    /// <summary>
    /// The find report: skip assets whose file is empty or missing, and refresh each asset's own stuck renditions.
    /// Assets that have no renditions at all use --renditions, or are skipped when it is not given.
    /// Assets that need the same renditions share a job.
    /// </summary>
    private List<WorkGroup>? LoadFromReport(string path)
    {
        if (!File.Exists(path))
        {
            Log.Error($"Report not found: {path}");
            return null;
        }

        var lines = File.ReadAllLines(path).Where(l => l.Trim().Length > 0).ToList();
        if (lines.Count == 0 || !lines[0].StartsWith("AssetId,FileName,FileStatus", StringComparison.OrdinalIgnoreCase))
        {
            Log.Error("This is not a report from the current 'find' (expected the columns AssetId,FileName,FileStatus,...). Run 'find' again.");
            return null;
        }

        var byRenditions = new Dictionary<string, WorkGroup>();
        int notFixable = 0, noRenditionsSkipped = 0;

        foreach (var line in lines.Skip(1))
        {
            var f = Csv.Split(line);
            if (f.Count < 6 || !long.TryParse(f[0], out var id)) continue;

            if (!string.Equals(f[4], "yes", StringComparison.OrdinalIgnoreCase))
            {
                notFixable++;
                continue;
            }

            // "preview (failed);thumbnail (pending)" → ["preview", "thumbnail"]
            var names = f[5].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(n => n != "(no renditions)")
                .Select(n => n.Contains(" (") ? n[..n.LastIndexOf(" (", StringComparison.Ordinal)] : n)
                .Distinct()
                .OrderBy(n => n)
                .ToArray();

            if (names.Length == 0)
            {
                if (Renditions.Length == 0) { noRenditionsSkipped++; continue; }
                names = Renditions;
            }

            var key = string.Join(";", names);
            if (!byRenditions.TryGetValue(key, out var group))
                byRenditions[key] = group = new WorkGroup(names, []);
            group.AssetIds.Add(id);
        }

        if (notFixable > 0)
            Log.Warn($"Skipped {notFixable} assets with an empty or missing file (re-upload them instead).");
        if (noRenditionsSkipped > 0)
            Log.Warn($"Skipped {noRenditionsSkipped} assets that have a file but no renditions at all. Pass --renditions=<names> to refresh them too.");

        return byRenditions.Values.ToList();
    }

    private async Task<long> CreateRefreshJobAsync(string[] renditions, long[] targets)
    {
        // 1. The job, created first so the description can link to it.
        var job = await Client.EntityFactory.CreateAsync("M.Job");
        job.SetPropertyValue("Job.Type", "MassEdit");
        job.SetPropertyValue("Job.State", "Created");
        job.SetPropertyValue("Job.Condition", "Pending");
        job.SetPropertyValue("Job.TargetCount", 0L);
        job.SetPropertyValue("Job.TargetsCompleted", 0L);
        var jobId = await Retry.RunAsync(() => Client.Entities.SaveAsync(job), "Create job");

        // 2. The description that tells the job what to do.
        var configuration = new JObject
        {
            ["$type"] = "Stylelabs.M.Base.MassEdit.MassEditJobDescription, Stylelabs.M.Base",
            ["Operations"] = new JArray
            {
                new JObject
                {
                    ["$type"] = "Stylelabs.M.Base.MassEdit.RefreshRenditionsOperation, Stylelabs.M.Base",
                    ["Renditions"] = new JArray(renditions.Cast<object>().ToArray()),
                    ["FailedOnly"] = FailedOnly,
                    ["RefreshHistory"] = true,
                    ["RefreshSubfiles"] = true,
                    ["RefreshUserRenditions"] = true
                }
            },
            ["FinalizeOperations"] = new JArray(),
            ["Targets"] = new JArray(targets.Cast<object>().ToArray())
        };

        var description = await Client.EntityFactory.CreateAsync("M.JobDescription");
        description.SetPropertyValue("Job.Configuration", configuration);
        description.GetRelation("JobToJobDescription", RelationRole.Child).SetIds(new[] { jobId });
        await Retry.RunAsync(() => Client.Entities.SaveAsync(description), "Create job description");

        // 3. Give the save a moment, then set the job to Pending so Content Hub picks it up.
        await Task.Delay(TimeSpan.FromSeconds(10));
        var loadConfig = new EntityLoadConfiguration(
            CultureLoadOption.Default,
            new PropertyLoadOption("Job.State", "Job.TargetCount"),
            RelationLoadOption.None);
        var saved = await Retry.RunAsync(() => Client.Entities.GetAsync(jobId, loadConfig), "Reload job")
            ?? throw new InvalidOperationException($"Job {jobId} was not found after saving.");
        saved.SetPropertyValue("Job.State", "Pending");
        saved.SetPropertyValue("Job.TargetCount", (long)targets.Length);
        await Retry.RunAsync(() => Client.Entities.SaveAsync(saved), "Start job");

        return jobId;
    }
}
