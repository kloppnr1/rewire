# rewire

One .NET 9 solution, `rewire.slnx`. Projects reference each other with `ProjectReference`. Nothing is published as a package.

## Layout

Organised by system and by migration side. A migration is a pair: a `From<Source>` that reads a system into the domain model, and a `To<Target>` that writes the domain model to a system. Neither side knows the other, so a new source or target is one new folder.

| Folder | What it holds | Projects |
|--------|---------------|----------|
| `src/Shared/` | Utilities every project may use | `DataMigration.Core`, `DataMigration.Output` (JSON Lines, CSV, Excel writers, JSON Lines diff, share delivery) |
| `src/Domain/` | The neutral domain model: customer, payer, contract, metering point, time series; `Supply` is a customer's current supply state (customer, metering points, payers, contracts, price lists) | `DataMigration.Domain`, `.Domain.Engros`, `.Domain.TimeSeries` |
| `src/Systems/<System>/` | Access to one system, no migration logic | Xellent: `DataMigration.XellentData`, `XellentInvestigationQueries`. Settl: `DataMigration.SettlApi`, `DataMigration.SettlClient` |
| `src/Migrations/From<Source>/` | Source system → domain model | FromXellent: `DataMigration.Domain.Xellent`. FromSettl: `DataMigration.FromSettl` (reader, snapshot, mapper) |
| `src/Migrations/To<Target>/` | Domain model → target system | ToSettl: `DataMigration.Migration.Library`, `TimeSeries.Core`, `TimeSeries.Migration`. ToSonWin: `DataMigration.ToSonWin` (typed, versioned SonWin customer model; no formats, no delivery). rewire stops at `customers.jsonl`; any format built from it belongs to its consumer, not here |
| `src/Apps/` | The programs and their config | `DataMigration.Migration` (MigrationCli), `DataMigration.OpsCli`, `TimeSeries.Cli`, `profiles/` |
| `tests/` | Same layout as `src/` | |
| `docs/` | Guides by area: `xellent/`, `settl/`, `xellent-to-settl/`, `timeseries/`, plus `production-runbook.md` | |
| `tools/` | Scripts: `settl-export.ps1` (deployed next to OpsCli), Xellent schema reference generator | |

Rules for the layout:

- `Systems/` and `Domain/` never reference `Migrations/` or `Apps/`. A `From` project never references a `To` project, or the other way round.
- A target reads only the domain model, never a source's own data. Add what a target needs to the domain model.
- Not yet split, to be done after the February 2027 migration: `DataMigration.Migration.Library` and `TimeSeries.Migration` still read Xellent themselves; `DataMigration.OpsCli.Library` mixes Xellent → Settl operations with the Settl export. Project and namespace names still start with `DataMigration.` from the old repos.

Read the area guide in `docs/` before changing code in it: [xellent](docs/xellent/CLAUDE.md) ([start](docs/xellent/ai/start.md)), [settl](docs/settl/CLAUDE.md) ([start](docs/settl/ai/start.md)), [xellent-to-settl](docs/xellent-to-settl/CLAUDE.md) ([start](docs/xellent-to-settl/ai/start.md)), [timeseries](docs/timeseries/CLAUDE.md) ([start](docs/timeseries/ai/start.md)). They were written for four separate repos: their NuGet packages, floating refs, per-repo branches, folder paths and solution files are out of date.

## Build and test

```powershell
dotnet build rewire.slnx
dotnet test rewire.slnx
```

Every test project is in `rewire.slnx` and runs on a clean clone: no VPN, no `testsettings.json`, no user-secrets. Unit test projects: `DataMigration.Core.Tests`, `DataMigration.Output.Tests`, `DataMigration.FromSettl.Tests`, `DataMigration.Domain.Tests`, `DataMigration.Domain.Engros.Tests`, `DataMigration.Domain.Xellent.Tests`, `DataMigration.SettlClient.Tests`, `DataMigration.Migration.Tests`, `DataMigration.OpsCli.Tests`, `TimeSeries.Core.Tests`, `TimeSeries.Cli.Tests`.

The two integration test projects, `DataMigration.OpsCli.IntegrationTests` and `TimeSeries.Xellent.IntegrationTests`, run whole flows against fakes: Xellent is SQLite in memory, Settl is an in-memory fake behind the real typed clients. They no longer touch the real Xellent or Settl. Some Settl tests pin what the code assumes about the API; see each project's README.

CLI smoke: `dotnet run --project src/Apps/DataMigration.Migration -- --help`, the same for `src/Apps/DataMigration.OpsCli`, and `dotnet run --project src/Apps/TimeSeries.Cli -- post --help --env featuretest` (TimeSeries.Cli loads config before it parses `--help`).

`nuget.config` lists nuget.org only.

## What this repo holds

Source code, tests and general how-to docs only. Plans, handoffs, deadlines, project status, production figures and real identifiers do not go here. Project tracking lives outside this public repo.

## No real data

Nothing from a real system goes in this repo: not in tests, docs, comments or examples. Test data is made up. A made-up metering point is 18 digits starting `57` with a wrong GS1 mod-10 check digit, so it can never be a real one; `571313199…` is Verdo's real prefix, so the prefix alone proves nothing. Customer numbers are `800001`–`800099` (no Xellent account lies there; padding only adds leading 9s; Settl owners start at 900000); the template customers are `800001` and `800002`. CPR values are fictitious, such as `1111110000`. CVR numbers are `10000001`–`10000199` with a failing mod-11 check. Company and person names are made up too (`Eksempel Kommune`, `Testfirma ApS`). `tools/realdata-guard/scan-real-data.js` enforces it: it flags every metering point id with a valid check digit, valid-date CPR values, CVR numbers next to a CVR/VAT field and customer numbers next to an account/customer field or flag, and prints them masked. It runs in the commit gate below, in `.githooks/pre-commit` and in GitHub Actions. Run it yourself with `node tools/realdata-guard/scan-real-data.js` (tracked files) or `--all` (also untracked). A proven exception goes in `.realdata-allow` with the reason.

## Local settings

This repository is public. The Settl gateway URLs, the Xellent server name and the server names in the docs are placeholders (`settl-*.example.invalid`, `XELLENT-SQL`, `APP-SERVER`, `STAGING-SERVER`). Put the real values in `appsettings.local.json` next to `appsettings.json` (DataMigration.Migration, DataMigration.OpsCli, TimeSeries.Cli). It overrides `appsettings.json` and is git-ignored. Never commit real host names, credentials or Settl's internal API descriptions.

## Commit gate

`.claude/hooks/pre-tool-guard.js` runs before every Bash and PowerShell call. It blocks Xellent queries that select personal columns, it blocks `git commit` when the real-data scan hits what is being committed, and it blocks `git commit` unless `rewire.slnx` builds and the affected unit tests pass. Affected means the test project's `ProjectReference` graph reaches a changed project, across folders. Put `RUN_INTEGRATION=1` in front of the commit when the change touches extraction, Settl mapping, Core/XellentData or a mutating CLI.

## Safety

- **Agents never connect to Verdo infrastructure**: not Settl, not Xellent, not the APIM gateways, not the servers, not any Verdo host, and not even to test whether it is reachable. Anything that needs it, the user runs. One exception: the private project-tracking repository on Azure DevOps that the user's session instructions name, through git only (clone, pull, push).
- Xellent (`XELLENT-SQL`; prod `AXDB50`, test `AXDB50_TEST`) and Settl hold real customer data. Reading is fine. Never write to Xellent. Never write to Settl production unless the user says so.
- No personal data in queries, logs, reports or transcripts: identifiers, counts and dates only. No `SELECT *`, no `sqlcmd -i`.
- Xellent and Settl need the corporate VPN. On the first "named pipe", "network-related" or "could not open a connection" error: stop, say the VPN is likely down, and wait.

## Mutation workflow

Production is dry-run. `production`, `production-hev` and `production-vhel` need the user's explicit yes for a hot run, every time.

1. Preview with `--dry-run` (or the command's documented plan mode). An unknown flag does not make a run safe.
2. Spot-check 2-3 changes from the preview against the source data.
3. Hot run on `featuretest`, then verify.

| CLI | `--dry-run` | `--env` | Default env |
|-----|------------|---------|-------------|
| OpsCli (mutating commands) | Command-specific; check first | Yes | `featuretest` unless overridden |
| MigrationCli `create` | Yes | Yes | `featuretest` |
| TimeSeries.Cli `post` | Yes | Yes | `featuretest` unless `--env` or `DOTNET_ENVIRONMENT` overrides it |

- Name the target explicitly. Environment variables and local config can override the default.
- Check each OpsCli command's write behaviour in DataMigration's guide; do not infer it from the name.
- `apply-aborabat-repair` is production-only and has no `--dry-run`: leaving out `--execute` shows its plan. Its reviewed workbook does not replace the user's yes.
- TimeSeries.Cli has no `staging` environment. `--offline` only changes where reads come from; posts still go to Settl.

## Production runs

When the user asks how to run something in production, give the steps from [docs/production-runbook.md](docs/production-runbook.md): build and publish on the laptop, copy to `C:\Services\DataMigration\TimeSeriesCli` on `APP-SERVER` without the build's `appsettings.json`, run on the server. Write out the exact commands for the task, with `--env` and, for `post`, `--dry-run` first. Never tell the user to put production credentials on the laptop or in user-secrets: they live only in the server's `appsettings.json`. A hot production run needs the user's explicit yes.

If a change edits `TimeSeries.Cli/appsettings.json`, say so, because the user must make the same edit by hand on the server.

## Domain rules

- Customer, Payer, MeteringPoint and Contract are independent top-level Settl entities with their own endpoints. Take the shortest API path to the entity you need; go through a parent only when you need the parent.
- Three identifiers, never mixed up: the EAN (13 digits, e-invoicing, on the Payer billing config), the metering point identification (18 digits, national id, the Settl lookup key) and the Settl GUID. An 18-digit number from Settl metering point data is an identification, not an EAN.
- Representation: normal merging uses same-CVR fingerprint or legal-contact DAR relationships; email is part of both keys. `CVR + TechnicGroup4` is the legacy rule for profiles with `Extraction.LegacyTg4Merge=true`. The lowest Accountnum is the representative. Code that turns a Xellent Accountnum into a Settl customer lookup must resolve the representative first, with XellentDomain's resolver. Never rebuild the merge keys.
- `migration-state.json` (DataMigration) is the only migration state. `migration-tracking.db` is dead.
- Time series timestamps are UTC, stored and sent. Never add a CET/CEST conversion to points. Danish calendar dates matter only for agreement, reading-period and window bounds.

## Git

Branch `develop`. Never push unless the user asks.
