using ContentHub.RenditionsTool;

const string Usage = """
Content Hub renditions tool

  find     Scan all assets, list the ones with pending or failed renditions,
           and check that each one really has a file (ok / empty file / no file).
           --env=<name>          Environment from appsettings.json (default: "Default")
           --out=<folder>        Where to write the files (default: .\output\<env>)
           --status=pending,failed  Statuses to look for (default: pending,failed)
           --include-empty       Also list assets that have no renditions at all
           --min-age-hours=<n>   Skip assets modified in the last n hours (default: 6)
           Writes stuck-renditions_<time>.csv, refresh-candidates.txt and needs-reupload-ids.txt.

  refresh  Start "Refresh renditions" jobs.
           --env=<name>
           --report=<csv>        The find report: each asset gets only its own stuck renditions,
                                 assets with an empty or missing file are skipped   (recommended)
           --ids=<file>          Or: a text file, one asset ID per line ...
           --renditions=<a,b>    ... with the rendition names to regenerate on every one of them.
                                 With --report, used only for assets that have no renditions at all.
           --batch=<n>           Assets per job, max 50 (default: 50)
           --delay=<seconds>     Pause between jobs (default: 120)
           --failed-only         Only regenerate renditions in the Failed state
           --whatif              Show the batches without creating any job
           --out=<folder>

Examples
  dotnet run -- find --env=Sandbox
  dotnet run -- refresh --env=Sandbox --report=output\Sandbox\stuck-renditions_20261130_010000.csv --whatif
  dotnet run -- refresh --env=Sandbox --ids=one-asset.txt --renditions=preview,thumbnail --whatif
""";

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Console.WriteLine(Usage);
    return 0;
}

var command = args[0].ToLowerInvariant();
var options = args.Skip(1)
    .Select(a => a.TrimStart('-').Split('=', 2))
    .ToDictionary(p => p[0].ToLowerInvariant(), p => p.Length > 1 ? p[1].Trim('"') : "true");

string? Opt(string name) => options.TryGetValue(name, out var v) ? v : null;
int IntOpt(string name, int fallback) => int.TryParse(Opt(name), out var v) ? v : fallback;

try
{
    var env = Settings.Load(Opt("env"));
    var output = Opt("out") ?? Path.Combine(Directory.GetCurrentDirectory(), "output", env.Name);
    var client = Settings.CreateClient(env);

    Log.Info($"Connecting to {env.Host} as {env.Username}...");
    await client.TestConnectionAsync();
    Log.Ok("Connected.");

    switch (command)
    {
        case "find":
            return await new FindCommand
            {
                Client = client,
                OutputDirectory = output,
                Statuses = (Opt("status") ?? "pending,failed").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                IncludeEmpty = Opt("include-empty") != null,
                MinAgeHours = IntOpt("min-age-hours", 6)
            }.RunAsync();

        case "refresh":
            var reportFile = Opt("report");
            var ids = Opt("ids");
            var renditions = Opt("renditions");
            if (reportFile == null && (ids == null || renditions == null))
            {
                Log.Error("refresh needs --report=<find csv>, or --ids=<file> with --renditions=<names>.");
                return 1;
            }
            return await new RefreshCommand
            {
                Client = client,
                ReportFile = reportFile,
                IdsFile = ids,
                Renditions = (renditions ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                OutputDirectory = output,
                BatchSize = IntOpt("batch", 50),
                DelaySeconds = IntOpt("delay", 120),
                FailedOnly = Opt("failed-only") != null,
                WhatIf = Opt("whatif") != null
            }.RunAsync();

        default:
            Log.Error($"Unknown command '{command}'.");
            Console.WriteLine(Usage);
            return 1;
    }
}
catch (Exception ex)
{
    Log.Error(ex.GetBaseException().Message);
    return 1;
}
