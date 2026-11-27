# MultiCountry FX Importer

This repository contains a .NET 8 solution for importing FX rates from multiple national banks via modular importers and pushing data to downstream APIs.

## Repository structure

```
MultiCountryFxImporter.slnx
MultiCountryFxImporter.Core/
  Interfaces/
    ICurrencyImporter.cs
    IBankCurrencyImporter.cs
    ICurrencyImporterResolver.cs
  Models/
    FxRate.cs
    WorkerScheduleOptions.cs
    BankModuleDefinition.cs

MultiCountryFxImporter.Infrastructure/
  MnbImporter.cs
  EcbImporter.cs
  BnrImporter.cs
  CurrencyImporterResolver.cs
  BankModuleCatalog.cs
  EcbApiOptions.cs
  BnrApiOptions.cs
  CurrencyRatesApiClient.cs

MultiCountryFxImporter.Api/
  Program.cs
  Controllers/
    CurrencyRatesImportController.cs
    ImportOptionsController.cs
    WorkerScheduleController.cs
    FxRateController.cs
  Views/
    Home/Index.cshtml
    WorkerSchedule/Index.cshtml

MultiCountryFxImporter.Worker/
  Program.cs
  Worker.cs
  Services/
    WorkerRunStateStore.cs
  Models/
    WorkerRunStateFile.cs

worker-schedule.json
```

## Key behaviors

* Configuration (IFS environments, company profiles, worker schedule, run state) is stored in SQLite `importer.db`; the legacy worker-schedule.json is imported once.
* Company import profiles assign each company to one bank module.
* Manual imports (`POST /api/imports`) and the worker share `CurrencyRatesImportService`; runs are stored in `import-history.db`.
* Worker daily deduplication key: `Environment|Company`.
* Dashboard (`/`) shows bank and IFS availability (`/api/dashboard`, cached 5 min).
* `ECB` module uses official ECB Data API (`format=csvdata`).
* `BNR` module uses National Bank of Romania XML feeds from `https://curs.bnr.ro/` (latest / 10 days / yearly file picked by requested dates).

## Build & Run

```bash
dotnet build
dotnet run --project MultiCountryFxImporter.Api
dotnet run --project MultiCountryFxImporter.Worker
```
