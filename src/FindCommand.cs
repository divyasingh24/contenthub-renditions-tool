using Newtonsoft.Json.Linq;
using Stylelabs.M.Base.Querying;
using Stylelabs.M.Framework.Essentials.LoadConfigurations;
using Stylelabs.M.Framework.Essentials.LoadOptions;
using Stylelabs.M.Sdk.Contracts.Base;
using Stylelabs.M.Sdk.WebClient;

namespace ContentHub.RenditionsTool;

/// <summary>
/// Scans every M.Asset and lists the ones whose renditions are stuck (pending) or failed.
/// It also checks the master file itself, because a refresh can only help when there is a real file to process:
///   ok         - the asset has a file with content       → candidate for a refresh
///   empty file - the file exists but is 0 bytes          → re-upload needed
///   no file    - the asset has no master file at all     → re-upload needed
/// Writes:
///   stuck-renditions_&lt;time&gt;.csv  full report (for people, and input for refresh --report)
///   refresh-candidates.txt        assets with a real file: try a refresh first
///   needs-reupload-ids.txt        assets with an empty or missing file: a refresh has nothing to process
/// </summary>
public sealed class FindCommand
{
    private const int PageSize = 50;

    public required IWebMClient Client { get; init; }
    public required string OutputDirectory { get; init; }
    public string[] Statuses { get; init; } = ["pending", "failed"];
    public bool IncludeEmpty { get; init; }
    public int MinAgeHours { get; init; } = 6;

    public async Task<int> RunAsync()
    {
        var query = Query.CreateQuery(entities => from e in entities
                                                  where e.DefinitionName == "M.Asset"
                                                  select e);
        query.Take = PageSize;

        // Renditions for the status, MainFile and FileName for the file check.
        var loadConfig = new EntityLoadConfiguration(
            CultureLoadOption.Default,
            new PropertyLoadOption("Renditions", "MainFile", "FileName"),
            RelationLoadOption.None);

        var cutoff = DateTime.UtcNow.AddHours(-MinAgeHours);
        var scroller = Client.Querying.CreateEntityScroller(query, TimeSpan.FromMinutes(5), loadConfig);
        var found = new List<Finding>();
        int scanned = 0, page = 0, skippedRecent = 0;

        Log.Info($"Scanning assets for renditions with status: {string.Join(", ", Statuses)}{(IncludeEmpty ? " (and assets with no renditions)" : "")}...");

        while (await Retry.RunAsync(() => scroller.MoveNextAsync(), $"Page {page + 1}"))
        {
            page++;
            foreach (var asset in scroller.Current.Items)
            {
                scanned++;

                // A rendition that is still being generated looks exactly like a stuck one, so skip fresh assets.
                if (asset.ModifiedOn is { } modified && modified.ToUniversalTime() > cutoff)
                {
                    skippedRecent++;
                    continue;
                }

                var stuck = GetStuckRenditions(asset, out var hasAny);
                if (stuck.Count == 0 && (hasAny || !IncludeEmpty))
                    continue;

                var (fileStatus, size) = CheckFile(asset);
                found.Add(new Finding(
                    asset.Id!.Value,
                    asset.GetPropertyValue<string>("FileName") ?? "",
                    fileStatus,
                    size,
                    stuck.Count > 0 ? stuck : ["(no renditions)"]));
            }

            if (page % 20 == 0)
                Log.Info($"...{scanned} assets scanned, {found.Count} found so far.");
        }

        Directory.CreateDirectory(OutputDirectory);
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var csvPath = Path.Combine(OutputDirectory, $"stuck-renditions_{stamp}.csv");
        var idsPath = Path.Combine(OutputDirectory, "refresh-candidates.txt");
        var notFixablePath = Path.Combine(OutputDirectory, "needs-reupload-ids.txt");

        var fixable = found.Where(f => f.CanRefresh).ToList();
        var notFixable = found.Where(f => !f.CanRefresh).ToList();

        await File.WriteAllLinesAsync(csvPath, found.Select(f => f.ToCsv()).Prepend(Finding.CsvHeader));
        await File.WriteAllLinesAsync(idsPath, fixable.Select(f => f.Id.ToString()));
        await File.WriteAllLinesAsync(notFixablePath, notFixable.Select(f => f.Id.ToString()));

        Log.Ok($"Scanned {scanned} assets across {page} pages ({skippedRecent} skipped as modified in the last {MinAgeHours}h). " +
               $"{found.Count} assets have stuck renditions.");
        Log.Ok($"  {fixable.Count} have a real file      → try a refresh");
        Log.Warn($"  {found.Count(f => f.FileStatus == FileStatus.Empty)} have an empty (0-byte) file → re-upload needed");
        Log.Warn($"  {found.Count(f => f.FileStatus == FileStatus.Missing)} have no file at all      → re-upload needed");
        Log.Ok($"Report:          {csvPath}");
        Log.Ok($"Refresh candidates: {idsPath}");
        Log.Ok($"Needs re-upload:    {notFixablePath}");
        return 0;
    }

    private List<string> GetStuckRenditions(IEntity asset, out bool hasAny)
    {
        var stuck = new List<string>();
        hasAny = false;

        if (asset.GetPropertyValue<JToken>("Renditions") is not JObject renditions)
            return stuck;

        foreach (var rendition in renditions.Properties())
        {
            hasAny = true;
            var status = rendition.Value is JObject body ? body["status"]?.Value<string>() : null;
            if (status != null && Statuses.Contains(status, StringComparer.OrdinalIgnoreCase))
                stuck.Add($"{rendition.Name} ({status})");
        }
        return stuck;
    }

    /// <summary>
    /// Reads the MainFile property: it must point to a stored file (locations) and that file must have content.
    /// filesizebytes is a string in Content Hub ("821"); the separate "filesize" field is often 0 even for real files.
    /// </summary>
    private static (FileStatus Status, long? Size) CheckFile(IEntity asset)
    {
        if (asset.GetPropertyValue<JToken>("MainFile") is not JObject mainFile)
            return (FileStatus.Missing, null);

        var hasLocation = mainFile["locations"] is JObject locations
                          && locations.Properties().Any(p => p.Value is JArray { Count: > 0 });
        if (!hasLocation)
            return (FileStatus.Missing, null);

        var sizeText = mainFile["properties"]?["filesizebytes"]?.ToString();
        if (!long.TryParse(sizeText, out var size))
            return (FileStatus.Ok, null); // size unknown: let the refresh try

        return size == 0 ? (FileStatus.Empty, 0) : (FileStatus.Ok, size);
    }
}

public enum FileStatus { Ok, Empty, Missing }

public sealed record Finding(long Id, string FileName, FileStatus FileStatus, long? SizeBytes, List<string> Renditions)
{
    public const string CsvHeader = "AssetId,FileName,FileStatus,FileSizeBytes,CanRefresh,Renditions";

    public bool CanRefresh => FileStatus == FileStatus.Ok;

    public string ToCsv() => string.Join(",",
        Id,
        Csv.Quote(FileName),
        FileStatus switch { FileStatus.Ok => "ok", FileStatus.Empty => "empty file", _ => "no file" },
        SizeBytes?.ToString() ?? "",
        CanRefresh ? "yes" : "no",
        Csv.Quote(string.Join(";", Renditions)));
}

public static class Csv
{
    public static string Quote(string value) => $"\"{value.Replace("\"", "\"\"")}\"";

    /// <summary>Splits one CSV line, honouring quotes (enough for the files this tool writes).</summary>
    public static List<string> Split(string line)
    {
        var fields = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { current.Append('"'); i++; }
                else if (c == '"') inQuotes = false;
                else current.Append(c);
            }
            else if (c == '"') inQuotes = true;
            else if (c == ',') { fields.Add(current.ToString()); current.Clear(); }
            else current.Append(c);
        }
        fields.Add(current.ToString());
        return fields;
    }
}
