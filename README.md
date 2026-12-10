# rewire

Tools for moving a Danish utility's customers, metering points and time series from **Xellent** (a utility billing system built on Microsoft Dynamics AX 2009) to a cloud billing platform with a REST API.

One .NET 9 solution covers the whole path: reading Xellent's SQL database, turning it into a source-agnostic domain model, creating the matching entities on the billing platform, moving the metering point time series, and checking afterwards that both sides agree.

```mermaid
flowchart LR
    X[(Xellent<br/>SQL Server)] --> XS["Systems/Xellent<br/>EF entities"]
    XS --> FX["Migrations/FromXellent<br/>Xellent → domain"]
    FX --> D["Domain<br/>source-agnostic model"]
    D --> TS["Migrations/ToSettl<br/>domain → platform,<br/>customers + time series"]
    TS --> SS["Systems/Settl<br/>typed HTTP client"]
    SS --> S[(Billing platform<br/>REST API)]
```

## Contents

- [Repository layout](#repository-layout)
- [Getting started](#getting-started)
- [Configuration](#configuration)
- [Running the tools](#running-the-tools)
- [Safety model](#safety-model)
- [Domain concepts](#domain-concepts)
- [Tests](#tests)
- [Documentation](#documentation)

## Repository layout

The code is organised by system and by migration side. A migration is a pair: a `From<Source>` that reads a system into the shared domain model, and a `To<Target>` that writes the model to a system. Because neither side knows the other, a new source or target is one new folder.

| Folder | What it holds | Main projects |
|--------|---------------|---------------|
| [`src/Shared/`](src/Shared) | Utilities every project may use | `DataMigration.Core` |
| [`src/Domain/`](src/Domain) | The source-agnostic domain model | `DataMigration.Domain` (Customer, Contract, MeteringPoint, …), `.Domain.Engros`, `.Domain.TimeSeries` |
| [`src/Systems/`](src/Systems) | Access to one system each, no migration logic | `Xellent/DataMigration.XellentData` (EF Core entities), `Settl/DataMigration.SettlApi` and `Settl/DataMigration.SettlClient` (the billing platform's contracts and typed client) |
| [`src/Migrations/`](src/Migrations) | Each side of a migration | `FromXellent/DataMigration.Domain.Xellent` (Xellent → domain loader, representative resolver, validators), `ToSettl/DataMigration.Migration.Library` (the `create` pipeline), `ToSettl/TimeSeries.Migration` (time series extract and post), `ToSonWin/DataMigration.ToSonWin` (the SonWin customer data model; `export-sonwin` stops at `customers.jsonl`, and any format built from it belongs to its consumer) |
| [`src/Apps/`](src/Apps) | The command-line tools | `DataMigration.Migration` (MigrationCli, `create`), `DataMigration.OpsCli` (reports, reconciliation, state generation, repairs), `TimeSeries.Cli` |
| [`tests/`](tests) | Tests, in the same layout as `src/` | |
| [`docs/`](docs) | Guides by area | `xellent/`, `settl/`, `xellent-to-settl/`, `timeseries/` |

## Getting started

You need the [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0). Building and testing need nothing else: no database, no network access to Xellent or the billing platform, and no secrets.

```bash
git clone https://github.com/kloppnr1/rewire
cd rewire
dotnet build rewire.slnx
dotnet test rewire.slnx
```

Check that the CLIs start:

```bash
dotnet run --project src/Apps/DataMigration.Migration -- --help
dotnet run --project src/Apps/DataMigration.OpsCli -- --help
dotnet run --project src/Apps/TimeSeries.Cli -- post --help --env featuretest
```

`TimeSeries.Cli` loads its configuration before it parses `--help`, so it needs `--env` even for help.

## Configuration

`appsettings.json` in each CLI has the full structure, but its host names are placeholders and every credential is empty:

| Placeholder | Stands for |
|-------------|-----------|
| `*.example.invalid` | The billing platform's API gateway of each environment |
| `XELLENT-SQL` | The Xellent SQL Server |
| `APP-SERVER`, `STAGING-SERVER` | The servers the tools are deployed to |

To run against real systems, create `appsettings.local.json` next to `appsettings.json` in `DataMigration.Migration`, `DataMigration.OpsCli` and `TimeSeries.Cli`. It is read after `appsettings.json`, overrides it key by key, and is git-ignored. Copy the structure from `appsettings.json` and fill in only what you need: the Xellent connection string, and for each environment under `Environments` the gateway `BaseUrl`, the subscription key and the credentials.

Never commit real host names or credentials. Production credentials belong only on the server that runs production; see [docs/production-runbook.md](docs/production-runbook.md).

### Environments

| `--env` | Billing platform | Xellent database |
|---------|-------|------------------|
| `featuretest` | Feature test | `AXDB50_TEST` |
| `production` | Production | `AXDB50` |
| `production-hev` | Production, HEV | `AXDB50` |
| `production-vhel` | Production, VHEL | `AXDB50` |

Always pass `--env`. Without it, `TimeSeries.Cli` falls back to `DOTNET_ENVIRONMENT` before `featuretest`. There is no `staging` environment.

## Running the tools

### MigrationCli: customer master data

`create` migrates the accounts in a profile (`src/Apps/profiles/*.json`). For each customer it creates or finds, in order: the customer, the payer, the metering points, the billing configuration, and the links between them. It is safe to run again: whatever already exists on the platform is found and reused.

```bash
# Read Xellent and report what would be created, without calling the billing platform at all
dotnet run --project src/Apps/DataMigration.Migration -- create <profile> --env featuretest --offline

# Read Xellent and the billing platform, report what would change, write nothing
dotnet run --project src/Apps/DataMigration.Migration -- create <profile> --env featuretest --dry-run

# Write to feature test
dotnet run --project src/Apps/DataMigration.Migration -- create <profile> --env featuretest
```

`create` is the only component that creates customers on the billing platform. Drift found later is fixed by running `create` again.

### OpsCli: reports, reconciliation and state

Mostly read-only. The main groups:

| Group | Commands |
|-------|----------|
| Reports | `report`, `report-meteringpoints`, `report-payers`, `report-meter-info`, `report-delivery-start`, `report-contract-impact`, `report-consumer2-duplicate`, `check-share-delivery`, `show-settlement-basis` |
| Comparison and reconciliation | `compare`, `compare-state`, `reconcile`, `reconcile-customer`, `reconcile-apply` |
| Invoice and migration state | `pull-state-sources`, `generate-state`, `build-migration-model` |
| Payments | `payment-match`, `payment-match-mp` |
| Exports and repairs | `export-active-customers`, `prepare-customer-payer-repair`, `prepare-aborabat-repair`, `apply-aborabat-repair` |
| Development | `extract-domain`, `generate-seed` |

Some commands write. Check each command's write behaviour in [src/Apps/DataMigration.OpsCli/README.md](src/Apps/DataMigration.OpsCli/README.md) before running it; do not infer it from the name.

### TimeSeries.Cli: time series

Reads metering point time series from Xellent, posts them to the billing platform and registers an externally invoiced period per metering point. Every metering point ends as done, skipped or excluded.

```bash
# Once: keep what the runs need from both systems on disk
dotnet run --project src/Apps/TimeSeries.Cli -- snapshot --env featuretest

# Check where every metering point stands; nothing is sent
dotnet run --project src/Apps/TimeSeries.Cli -- post --all --env featuretest --offline --dry-run --force

# Send the ready ones
dotnet run --project src/Apps/TimeSeries.Cli -- post --all --env featuretest --offline --force

# Progress of the last or running run
dotnet run --project src/Apps/TimeSeries.Cli -- progress --env featuretest
```

The full workflow, states and reports are in [docs/timeseries/README.md](docs/timeseries/README.md). `--offline` only changes where reads come from; posts are still sent. Only `--dry-run` stops the writes.

## Safety model

The tools touch real customer data, so they are built to make the safe path the default:

- **Dry run first.** Every command that writes has a `--dry-run` or plan mode. Preview, spot-check two or three changes against the source data, run on `featuretest`, verify, and only then consider production.
- **Production is dry-run unless someone says otherwise.** A hot run on `production`, `production-hev` or `production-vhel` needs an explicit decision every time.
- **Xellent is read-only.** Nothing in this repository writes to Xellent.
- **No personal data in output.** Queries, logs and reports carry identifiers, counts and dates, not names or addresses.
- **Stop on the first failure.** Runs stop at the first error unless `--force` is set. Writes already made are not rolled back.

## Domain concepts

A few rules that are easy to get wrong:

- **Customer, payer, metering point and contract** are independent top-level entities on the billing platform, each with its own endpoints.
- **Three identifiers that must not be mixed up:** the EAN (13 digits, used for e-invoicing, on the payer's billing configuration), the metering point identification (18 digits, the national id and the platform's lookup key) and the platform's GUID.
- **Representation.** Xellent accounts that belong to the same legal customer are merged into one customer on the billing platform. The account with the lowest account number is the representative and the only one the platform knows. Code that looks up a Xellent account on the platform must resolve the representative first, with the resolver in `DataMigration.Domain.Xellent`. See [docs/xellent-to-settl/representation-principle.md](docs/xellent-to-settl/representation-principle.md).
- **Time series timestamps are UTC**, stored and sent. Danish calendar dates matter only for agreement, reading-period and window bounds.

## Tests

`dotnet test rewire.slnx` runs every test project:

- **Unit tests** under `tests/`, in the same layout as `src/`.
- **Integration tests** (`DataMigration.OpsCli.IntegrationTests`, `TimeSeries.Xellent.IntegrationTests`) run whole flows against fakes: Xellent is SQLite in memory and the billing platform is an in-memory fake behind the real typed clients.
- **Profile regression tests** in `DataMigration.Migration.Tests` run the real `create` pipeline in dry-run mode over seed data in `Fixtures/SeedData/`. The seed data is pseudonymised: `generate-seed` replaces names, addresses, email, phone numbers, CPR and access codes before it writes a file, while keeping the relationships the tests depend on.

### No real data

The repository holds no data from real systems. Test data is made up. A made-up metering point id is 18 digits starting with `57` and carries a wrong GS1 mod-10 check digit, so it can never match a real one. Customer numbers are `800001`–`800099`, a range no real account uses; the template customers are `800001` and `800002`. CPR values are fictitious (`1111110000` and the like). CVR numbers are `10000001`–`10000199` with a failing mod-11 check, and company and person names are made up. A scan enforces it on every push and pull request; it flags metering point ids with a valid check digit, CPR-like values, CVR numbers and customer numbers, and prints them masked. Run it locally, and turn it on as a pre-commit hook once per clone:

```bash
node tools/realdata-guard/scan-real-data.js        # tracked files; --all adds untracked files
git config core.hooksPath .githooks                # scan staged content before each commit
```

A value proven to be made up that cannot be changed goes in `.realdata-allow`, with the reason.

## Documentation

| Topic | Where |
|-------|-------|
| Deploying and running in production | [docs/production-runbook.md](docs/production-runbook.md) |
| Xellent data model and field meanings | [docs/xellent/xellent-model-guide.md](docs/xellent/xellent-model-guide.md), [xellent-datamodel.md](docs/xellent/xellent-datamodel.md), [xellent-field-semantics.md](docs/xellent/xellent-field-semantics.md) |
| Domain model | [docs/xellent/domain-model.md](docs/xellent/domain-model.md) |
| Billing platform data object model | [data object model](docs/settl/settl-data-object-model.md) |
| How each Xellent field reaches the platform | [update map](docs/xellent-to-settl/settl-update-map.md) |
| Merging accounts into customers | [docs/xellent-to-settl/representation-principle.md](docs/xellent-to-settl/representation-principle.md) |
| Daylight saving time in time series | [docs/timeseries/dst-handling.md](docs/timeseries/dst-handling.md) |
| Public API specifications | [docs/xellent-to-settl/billing_public_api.json](docs/xellent-to-settl/billing_public_api.json), [market_public_api.json](docs/xellent-to-settl/market_public_api.json) |
| Guides for AI assistants | `CLAUDE.md` in the root and in each `docs/<area>/`, and each area's `docs/<area>/ai/start.md` |

The platform's internal API descriptions are not published in this repository.

## License

[MIT](LICENSE)
