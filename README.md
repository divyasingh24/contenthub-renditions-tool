# Content Hub Renditions Tool

A small .NET 8 console app that finds and refreshes stuck renditions in Sitecore Content Hub.

- **find** scans every asset, lists the ones with renditions stuck in `pending` or `failed`, and checks that each one really has a file.
- **refresh** starts "Refresh renditions" jobs for those assets, in small, paced batches.

> Built while troubleshooting missing previews and thumbnails on a Content Hub project in 2026, and published as a generic tool in November 2026.

## Why

Sometimes an asset shows no preview or thumbnail even though it has a file. The reason can be anything: processing failed inside Content Hub, the file is corrupted or empty, or the format has no image to render. In the UI you only find these one by one. This tool finds them all, tells you which ones a refresh can help, and refreshes only the renditions that are stuck.

## 1. Prerequisites

- .NET 8 SDK (`dotnet --version`)
- An OAuth client in Content Hub: **Manage → OAuth clients → New OAuth client**. Note its Client ID and Client secret.
- A Content Hub user that can read assets and create jobs.

## 2. Configure

`src/appsettings.json` holds the instance host. Set `Host` to your own instance URL.

Put secrets in `src/appsettings.local.json`, which is git-ignored:

```json
{
  "Environments": {
    "Sandbox": {
      "ClientId": "<client id>",
      "ClientSecret": "<client secret>",
      "Username": "<user name>",
      "Password": "<password>"
    }
  }
}
```

Leave `Password` out: the tool asks for anything that is empty when it starts, and hides what you type.
To add another instance, add another entry under `Environments` with its own `Host`.

## 3. Run

```powershell
cd src

# 1. Find stuck renditions and check each asset's file
dotnet run -- find --env=Sandbox

# 2. Dry run: show the jobs, create nothing
dotnet run -- refresh --env=Sandbox --report=output\Sandbox\stuck-renditions_<time>.csv --whatif

# 3. Refresh for real
dotnet run -- refresh --env=Sandbox --report=output\Sandbox\stuck-renditions_<time>.csv
```

`find` checks the master file of every asset it reports:

| FileStatus | Meaning | What to do |
|---|---|---|
| `ok` | The asset has a file with content | Try a refresh |
| `empty file` | The file exists but is 0 bytes | Upload the file again |
| `no file` | The asset has no master file | Upload a file |

It writes three files to `output\<env>\`:

- `stuck-renditions_<time>.csv`: AssetId, FileName, FileStatus, FileSizeBytes, CanRefresh, Renditions
- `refresh-candidates.txt`: assets with a real file, where a refresh is worth trying
- `needs-reupload-ids.txt`: assets with an empty or missing file, where a refresh has nothing to process

A refresh does not always help. If a rendition is still stuck after a refresh, the file itself (format, content, corruption) is usually the cause, and a new upload is the next step.

`refresh --report` reads that CSV, skips the assets with an empty or missing file, and refreshes **only each asset's own failed or pending renditions**. Assets that need the same renditions share a job.

To refresh one asset or a hand-made list, use `--ids` with `--renditions`:

```powershell
Set-Content one-asset.txt "12345"
dotnet run -- refresh --env=Sandbox --ids=one-asset.txt --renditions=preview,thumbnail --failed-only --whatif
```

Watch the jobs under **Manage → Jobs**, then run `find` again. A job marked "Success" means the refresh request was queued, so check the asset itself afterwards.

## Options

| Command | Option | Default | Meaning |
|---|---|---|---|
| both | `--env` | `Default` in appsettings | Which instance to use |
| both | `--out` | `output\<env>` | Output folder |
| find | `--status` | `pending,failed` | Rendition statuses to report |
| find | `--include-empty` | off | Also list assets with no renditions |
| find | `--min-age-hours` | `6` | Skip assets modified recently (still processing) |
| refresh | `--report` | | The find CSV (recommended) |
| refresh | `--ids` | | File with one asset ID per line (needs `--renditions`) |
| refresh | `--renditions` | | Rendition names; with `--report`, used only for assets that have no renditions at all |
| refresh | `--batch` | `50` | Assets per job (max 50) |
| refresh | `--delay` | `120` | Seconds between jobs |
| refresh | `--failed-only` | off | Only regenerate renditions in the Failed state |
| refresh | `--whatif` | off | Show the jobs without creating them |

## Notes

- **Start on a sandbox, and always run `--whatif` first.** On a shared or production instance, agree on the timing with your team: refreshing many assets adds load to media processing.
- The refresh job JSON is the format Content Hub uses internally for mass edits; it is not a documented public API. Re-check it after Content Hub upgrades.
- If the `Stylelabs.M.Sdk.WebClient` package version gives build errors, pin it in the `.csproj` to the version that matches your instance.
- Never commit `appsettings.local.json` or any client ID, secret or password.

## License

MIT, see [LICENSE](LICENSE).
