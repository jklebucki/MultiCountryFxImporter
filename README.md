<img src="MultiCountryFxImporter.Api/wwwroot/favicon.svg" alt="MultiCountryFxImporter logo" width="72" height="72" align="right" />

# MultiCountry FX Importer

[ ![.NET](https://img.shields.io/badge/.NET-8.0-blue)](https://dotnet.microsoft.com/)
[ ![ASP.NET Core](https://img.shields.io/badge/ASP.NET%20Core-8.0-green)](https://docs.microsoft.com/en-us/aspnet/core/)
[ ![CsvHelper](https://img.shields.io/badge/CsvHelper-33.1.0-orange)](https://joshclose.github.io/CsvHelper/)

A .NET 8 solution for importing foreign exchange rates from multiple national banks using modular bank importers and exporting them to IFS/API/CSV flows.

## Features

* **ASP.NET Core Web API**: Dashboard (bank/IFS availability), manual import, company profiles, schedule and logs UI
* **Background Worker**: Scheduled imports using HostedService and JSON schedule file
* **Bank Modules**: One module per bank (`MNB`, `ECB`, `BNR`) with resolver-based selection
* **MNB SOAP Integration**: XML parsing with unit normalization
* **ECB Data API Integration**: CSV parsing from `https://data-api.ecb.europa.eu/`
* **BNR XML Integration**: National Bank of Romania reference rates (RON) from `https://curs.bnr.ro/` (`nbrfxrates.xml`, `nbrfxrates10days.xml`, `files/xml/years/nbrfxrates{yyyy}.xml`), `multiplier` mapped to rate unit
* **Company Profiles**: Company → bank assignment with one set of IFS import settings for every company
* **CSV Export**: CsvHelper-based export endpoints (`/api/FxRate/csv*`, MNB only, not shown in the UI)

## Tech Stack

* **Framework**: .NET 8.0
* **Web Framework**: ASP.NET Core
* **Integration**: SOAP/REST APIs, XML/CSV parsing
* **Architecture**: Clean Architecture (Core, Infrastructure, API, Worker)

## Getting Started

### Prerequisites

* .NET SDK 9.0.200 or newer to build the solution file (`MultiCountryFxImporter.slnx`, XML solution format); the projects target .NET 8.0
  (`dotnet publish` of a single `.csproj`, as in `build_all.sh`, works with the .NET 8 SDK as well)

### Build & Run

```bash
# Build the solution
dotnet build

# Run the API
dotnet run --project MultiCountryFxImporter.Api

# Run the Worker (in another terminal)
dotnet run --project MultiCountryFxImporter.Worker
```

## Tests

```bash
dotnet test MultiCountryFxImporter.Tests
```

xUnit tests cover the BNR/ECB parsers and feed selection, availability probes, the shared import service (validation,
rescaling, ValidFrom policies, IFS failures), the config store migration, SQLite history, worker run state and API validation.
They use in-memory fakes only (no network, no IFS). The test project rolls forward to newer .NET runtimes.

## Configuration storage (SQLite)

The import configuration — IFS environments (incl. encrypted secrets), company profiles, the worker schedule — and the
worker run state are stored in **`importer.db`** (SQLite, WAL) next to the path configured in `WorkerScheduleConfig:Path`,
shared by the API and the Worker. Import history stays in `import-history.db`.

* On its first start the API imports the legacy `worker-schedule.json` (with the old migrations) and `worker-run-state.json`
  into the database once. The JSON files are left untouched and are no longer used; edit everything in the UI.
* Until the API has done that, the Worker reads `worker-schedule.json` read-only.
* `build_all.sh` keeps `importer.db`, `import-history.db` and `keys/` across deployments.

## Deployment (`build_all.sh`)

Run on the server from the repository checkout: `sudo ./build_all.sh`. The script

1. pulls (`--ff-only`) and re-runs itself from the pulled revision,
2. publishes the API and the Worker into `.publish-staging/` while the services keep running (a failed build changes nothing),
3. stops the services and carries over everything in `publish/` except the two application directories
   (`worker-schedule.json`, `*.db`, `keys/`, `auth-keys/`, …) plus `logs/` and the legacy `worker-run-state.json` of each application,
4. moves `publish/` to `.publish-previous/` and the staging build to `publish/`,
5. refreshes the systemd units, starts the API, waits until it answers on port 5999 and then starts the Worker.

`appsettings*.json` always come from the repository. `sudo ./build_all.sh --rollback` restores `.publish-previous/`
(build and data as they were before the deployment); `--skip-pull` publishes the current checkout.

Forgotten password without a working e-mail reset: `sudo -u www-data python3 scripts/auth-password.py check|reset <login>`
on the server checks the typed password against `auth.db` or sets a new one (hidden prompt, backup of `auth.db` first).

## IFS Environments

IFS environments and their connection to the CurrencyRates API (AJKCloudBridge) are configured in the application
(**IFS Environments** page, `GET|PUT /api/ifs-environments`, Admin/PowerAdmin) and stored in the importer database:

* `code`, `displayName`, `description`, `isProduction` (manual import needs a typed confirmation), `isDefault`, `enabled`
* `connection.baseUrl`, `connection.remoteEnvironment` (environment name in the API, defaults to the code), `connection.timeoutSeconds`
* `connection.authType`: `None`, `ApiKey` (header, default `X-Api-Key`), `Basic` (username + password), `Bearer`,
  `OAuth2ClientCredentials` (token URL, client ID, scope; tokens are cached and refreshed on 401)
* the secret (API key / password / token / client secret) is encrypted with ASP.NET Core Data Protection
  (`connection.protectedSecret`). The key ring lives in `keys/` next to `importer.db` and is shared by the API and the Worker.
  Secrets are write-only: the API never returns them (only `hasSecret`) and never logs them.
* **Test connection** reads the currency list of a company enabled for the environment, using the saved settings.

Rules: imports into unknown or disabled environments are rejected; an environment used by the worker schedule cannot be
disabled or removed. When the configuration database is created, `CurrencyRatesApi:AvailableEnvironments`,
`DefaultIfsEnvironment` and `BaseUrl` from appsettings fill in what the legacy JSON file does not have; after that they are only a fallback.

> Keep `keys/` when redeploying (`build_all.sh` carries it over) and readable only by the service account.
> Without it the stored secrets cannot be decrypted and must be entered again. On Linux the key files are not encrypted at rest.
>
> The sign-in cookies and Identity tokens use a separate key ring in `auth-keys/` next to `auth.db` (also carried over
> by `build_all.sh`). Without it every restart of the API would sign everybody out.

## Company Import Profiles

Every IFS company has exactly one import profile (stored in the importer database, edited on the **Companies** page /
`PUT /api/company-profiles`):

| Field | Meaning |
|---|---|
| `company` | IFS company code |
| `bankModule` | Rate source: `MNB`, `ECB`, `BNR` |
| `refCurrencyCode` | Optional; defaults to the bank currency (`HUF`, `EUR`, `RON`) |
| `currencyType`, `cTableNo` | IFS currency type and table (table defaults to the bank code) |
| `defaultDirectCurrencyRateRound` | Decimals when IFS has none for a currency; empty = bank default (MNB 2, ECB 5, BNR 4 – the precision each bank publishes) |
| `environments` | Allowed IFS environments (empty = all) |
| `enabled` | Disabled companies are not imported |

Manual imports and the worker use the same pipeline (`CurrencyRatesImportService`): profile → IFS company currencies →
bank rates → IFS `import-single`. The bank's rate date is sent as `validFrom` unchanged – no date shifting; IFS applies its
own accounting rules for which rate is used on which date. When the bank quotes a currency per N units (e.g. HUF per 100) and IFS uses a different
conversion factor, the rate is rescaled to the IFS factor. Every run is recorded in `import-history.db` (SQLite, next to
`importer.db`).

When the legacy `worker-schedule.json` has no `companyProfiles`, the one-time import creates one profile per company found
in the schedule, using the old per-entry `bankModule` (missing = `MNB`).

## Worker Schedule

The Worker Schedule page is a **company × IFS environment** matrix: tick a pair to import it once a day and set the
time (server local time, shown on the page). A newly ticked pair gets the bank's publication time converted to the server
time zone + 10 minutes (MNB 12:00 Budapest, ECB 16:00 Frankfurt, BNR 13:00 Bucharest → e.g. 12:10 / 16:10 / 12:10 on a
server in Poland; earlier on a UTC server). Times before the bank's publication are flagged, because the worker would then
import the previous day's rates. Only environments allowed for the company are offered.

## E-mail and Daily Report

**Admin → E-mail & daily report** (`/admin/email`, Admin role) configures the SMTP server used by the whole application
(daily report and password-reset e-mails; the `Smtp` section of appsettings is only a fallback while nothing is saved there)
and the daily report. Settings are stored in `importer.db`; the SMTP password is encrypted with the `keys/` key ring and
never returned by the API.

* SMTP: server, port, encryption (STARTTLS / SSL on connect / automatic / none), optional login, sender, Reply-To.
  Sending uses MailKit. **Send test** sends a short message with the saved settings.
* Daily report: send time (server local time), list of recipients, installation name and optional application URL.
  **Preview** shows the report as it would be sent now, **Send now** sends it immediately without changing the schedule.
  A missed report (API down) is sent when the API starts again the same day; a failed send is retried twice, 10 minutes apart.
* Contents: the previous run of every scheduled company × environment pair (failed, partial and *missed* runs are errors),
  manual imports of the last 24 hours, and the current status of the Worker (heartbeat written to `importer.db` every
  minute; older than 5 minutes = not running), the bank sources and every enabled IFS environment.
* Subject: `ERRORS (n) | <name> daily import report <date>` when there are errors; otherwise
  `<name> daily import report <date> | all OK` (or `| OK, n warnings`) – the word ERRORS does not appear.
* Deliverability: multipart text + HTML, no images or scripts, Message-ID in the sender domain, `Auto-Submitted:
  auto-generated`. Send through an authenticated company mail server from an address of a domain with SPF, DKIM and DMARC.

## API

All endpoints require sign-in; imports and configuration changes require the `Admin` or `PowerAdmin` role.

* `GET /api/dashboard?refresh=` – bank and IFS availability (cached 5 min) + latest import per company
* `POST /api/imports` – `{ environment, company, mode: Current|Date|Range, from, to, dryRun }`
* `GET /api/imports/history?company=&take=`
* `GET|PUT /api/ifs-environments`
* `GET|PUT /api/company-profiles`
* `GET|PUT /api/worker-schedule` – schedule entries are `environment + company + runAtLocalTime` (one per pair)
* `GET /api/import-options`
* `GET|PUT /api/admin/email`, `POST /api/admin/email/test`, `POST /api/admin/email/send-report`, `GET /api/admin/email/preview` (Admin)
* Legacy: `POST /api/CurrencyRatesImport/current|date?company=...&environment=...&bankModule=...` – same pipeline;
  a `bankModule` different from the company profile is rejected

## How To Add Another Bank Module

1. Add an importer class implementing `IBankCurrencyImporter` in `MultiCountryFxImporter.Infrastructure`.
2. Define `ModuleDefinition` (`Code`, `DisplayName`, `DefaultRefCurrencyCode`, `PublicationTime`, `PublicationTimeZoneId`).
3. Implement `ProbeAsync` with `BankProbe.RunAsync` (latest publication date only, no snapshot files).
4. Register the importer in API and Worker DI as `IBankCurrencyImporter`, and bind its options in both `Program.cs` files.
5. Assign the bank to a company on the Companies page and check the Dashboard.

## Notes

* Reference currency defaults are bank-specific (`MNB=HUF`, `ECB=EUR`, `BNR=RON`) with global fallback.
* BNR: the legacy `https://www.bnr.ro/nbrfxrates.xml` URLs redirect to the BNR home page; use `BnrApi:BaseUrl = https://curs.bnr.ro/`. Rates are published on Romanian banking days around 13:00 Bucharest time.
* The worker deduplicates daily runs by `Environment + Company` (older state keyed per bank module is migrated).
* The solution follows clean architecture principles for maintainability.
