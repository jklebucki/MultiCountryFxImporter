# Plan wdrożenia: bank BNR (Rumunia), profile importu spółek, dashboard statusu banków, ręczny import

Status: **etap 1 zrobiony (moduł BNR)**, etapy 2–6 do akceptacji · data: 2026-11-27

## 0. Cel

1. Dodać moduł banku **BNR – Banca Națională a României** jako źródło kursów dla rumuńskiej spółki (SRL) w IFS.
2. Wprowadzić **przypisanie spółka → bank** (profil importu spółki), jedno dla API, UI i Workera. Konfiguracja importu ma być taka sama dla wszystkich spółek.
3. Usunąć z frontu obecne karty „endpointów” (Import Current / Import for Date / Fetch CSV / Fetch CSV for Date) i w ich miejsce zrobić **dashboard dostępności API banków** (oraz IFS).
4. Dodać zakładkę **Ręczny import**, działającą tak samo dla każdej spółki i banku (bank wynika z profilu spółki, a nie z ręcznego wyboru).

---

## 1. Źródło danych: BNR

**Dlaczego BNR?** Kurs referencyjny BNR jest kursem urzędowym w Rumunii: do ewidencji księgowej (OMFP 1802/2014) i do VAT (Codul fiscal, art. 290). Tak samo jak MNB dla KFT. Źródło jest publiczne, bez autoryzacji i bez klucza API.

| Feed | URL | Zastosowanie |
|---|---|---|
| Bieżący | `https://curs.bnr.ro/nbrfxrates.xml` | import „current” i health check (~2 KB) |
| Ostatnie 10 sesji | `https://curs.bnr.ro/nbrfxrates10days.xml` | import dla daty z ostatnich ~2 tygodni |
| Rok | `https://curs.bnr.ro/files/xml/years/nbrfxrates{yyyy}.xml` | import dla starszej daty / zakresu (~350 KB) |
| XSD | `https://curs.bnr.ro/xsd/nbrfxrates.xsd` | walidacja / dokumentacja |

> ⚠️ Stare adresy `https://www.bnr.ro/nbrfxrates.xml` i `/files/xml/years/...`, które podaje większość poradników, **po przebudowie strony BNR przekierowują (302) na stronę główną**. Sprawdzone 2026-11-27: działa tylko host `curs.bnr.ro` (HTTP 200, `text/xml`, nie wymaga User-Agent). Adres bazowy trzymamy w konfiguracji (`BnrApi:BaseUrl`).

**Format** (sprawdzony na żywym feedzie z 2026-11-27):

```xml
<DataSet xmlns="https://www.bnr.ro/xsd">
  <Header><PublishingDate>2026-11-27</PublishingDate><MessageType>DR</MessageType></Header>
  <Body>
    <OrigCurrency>RON</OrigCurrency>
    <Cube date="2026-11-27">
      <Rate currency="EUR">5.3434</Rate>
      <Rate currency="HUF" multiplier="100">1.4442</Rate>
      ...
    </Cube>
  </Body>
</DataSet>
```

- Waluta referencyjna to **RON**. Kursy są w notowaniu bezpośrednim (RON za 1 jednostkę waluty, albo za `multiplier` jednostek).
- `multiplier` (HUF, JPY, KRW, IDR, ISK = 100) mapujemy na `FxRate.RateUnit`. To ta sama semantyka, co jednostka w MNB.
- Plik 10-dniowy i roczny zawierają wiele elementów `<Cube date=…>`.
- Feed zawiera też `XAU` (złoto) i `XDR` (SDR). Odpadną same przez filtr walut spółki z IFS.
- Kursy są publikowane w **rumuńskie dni robocze ok. 13:00 czasu Bukaresztu (12:00 PL)**. W weekendy i rumuńskie święta nie ma publikacji.
- Filtrowania walut nie ma po stronie serwera, więc filtrujemy po stronie klienta (tak jak dziś filtr walut spółki).

## 2. Stan obecny i problemy, które plan rozwiązuje

- Logika importu jest **zdublowana**: `CurrencyRatesImportController.ImportRatesAsync` i `Worker.ProcessEnvironmentAsync` robią to samo (pobranie walut spółki → kursy → mapowanie → `import-single`), a różnią się szczegółami (Worker loguje brakujące waluty, kontroler nie).
- Bank wybiera się ręcznie przy każdym imporcie albo w każdym wpisie harmonogramu. Gdy go zabraknie, system **po cichu bierze MNB** (`BankModuleCatalog.DefaultModuleCode`). Dla spółki rumuńskiej skończyłoby się to wysłaniem kursów HUF z MNB do IFS SRL. Dziś nic tego nie blokuje.
- Parametry importu (`CurrencyType`, `RefCurrencyCode`, `DefaultDirectCurrencyRateRound`) leżą osobno w `CurrencyRatesImport` (API) i `Worker` (Worker), z domyślnym `RefCurrencyCode = HUF`.
- 🔒 **`CurrencyRatesImportController` nie ma `[Authorize]`**. Każdy, kto ma dostęp sieciowy do API, może dziś wypchnąć kursy do IFS PROD. Naprawiamy to przy okazji (pkt 5).
- `FxRateController` (CSV) działa tylko na module domyślnym (MNB) przez `ICurrencyImporter`.

## 3. Model: profil importu spółki

Nowa sekcja `companyProfiles` w tym samym pliku co harmonogram (`worker-schedule.json`). Worker już go przeładowuje (`reloadOnChange`), API już go zapisuje (`WorkerScheduleStore`), a deployment i `.gitignore` już go obsługują. Nie dochodzi więc nowy plik ani nowa ścieżka.

```json
{
  "companyProfiles": [
    {
      "company": "KFT",
      "displayName": "… Kft. (HU)",
      "bankModule": "MNB",
      "refCurrencyCode": "HUF",
      "currencyType": "1",
      "defaultDirectCurrencyRateRound": 2,
      "cTableNo": "MNB",
      "validFromPolicy": "SameDay",
      "environments": ["PROD", "TEST", "SZKOL"],
      "enabled": true
    },
    {
      "company": "<KOD_SRL_W_IFS>",
      "displayName": "… SRL (RO)",
      "bankModule": "BNR",
      "refCurrencyCode": "RON",
      "currencyType": "1",
      "defaultDirectCurrencyRateRound": 4,
      "cTableNo": "BNR",
      "validFromPolicy": "SameDay",
      "environments": ["TEST"],
      "enabled": true
    }
  ],
  "workerSchedule": {
    "environments": [
      { "environment": "TEST", "company": "KFT", "runAtLocalTime": "12:05:00" },
      { "environment": "TEST", "company": "<KOD_SRL_W_IFS>", "runAtLocalTime": "12:30:00" }
    ]
  }
}
```

Zasady:

- **Jedna spółka → jeden bank.** Bank zawsze wynika z profilu. `bankModule` w wpisie harmonogramu staje się przestarzały: przy odczycie jest ignorowany (lub, przy niezgodności z profilem, zgłaszany jako błąd walidacji), a przy zapisie usuwany.
- Brak profilu = **błąd** („Spółka X nie ma przypisanego banku”), a nie ciche użycie MNB.
- `refCurrencyCode`, `cTableNo` i zaokrąglenie mają wartości domyślne z `BankModuleDefinition`, a profil może je nadpisać.
- `validFromPolicy`: `SameDay` (data kursu = `ValidFrom`, jak dziś) albo `NextBankingDay` (kurs z dnia D obowiązuje w IFS od D+1). **Decyzja dla SRL należy do księgowości RO** (zob. pkt 9).
- **Migracja:** przy pierwszym odczycie, gdy `companyProfiles` nie istnieje, profile powstają z unikalnych par `company + bankModule` z obecnego harmonogramu i z wartości `CurrencyRatesImport`/`Worker`. Dla obecnego KFT nic się nie zmienia w działaniu.

Nowe typy w `Core/Models`: `CompanyImportProfile`, `ValidFromPolicy`. `WorkerScheduleFile` dostaje `CompanyProfiles`.

## 4. Wspólna usługa importu (jedna metoda dla wszystkich)

`Infrastructure/CurrencyRatesImportService.cs` implementuje `ICurrencyRatesImportService` (Core):

```csharp
Task<ImportRunResult> RunAsync(ImportRunRequest request, CancellationToken ct);
// ImportRunRequest: Environment, Company, Mode (Current | Date | Range), From?, To?, DryRun, Trigger (Manual | Scheduler), User?
// ImportRunResult: Company, BankModule, Environment, per-date results, missingCurrencies, fetchedRates (dla podglądu), duration, status
```

Kroki: profil → walidacja środowiska → `GetCompanyCurrenciesAsync` → `importer.ImportAsync` → filtr walut i dat → zastosowanie `ValidFromPolicy` → mapowanie na `CurrencyRatesImportRequest` (z profilu) → `ImportRatesAsync` (pomijane, gdy `DryRun`) → wynik.

- Z usługi korzystają **kontroler API i Worker**. Usuwamy zdublowany kod z obu miejsc.
- `DryRun` zasila podgląd w zakładce ręcznego importu.
- Każde uruchomienie zapisuje wpis do `import-history.json` (lub do tabeli w istniejącym `auth.db` → do decyzji, zob. pkt 9). Historia zasila dashboard: ostatni import każdej spółki.

## 5. Zmiany w API

| Endpoint | Zmiana |
|---|---|
| `GET /api/company-profiles` | nowy: lista profili (zalogowani) |
| `PUT /api/company-profiles` | nowy: zapis z walidacją (`Admin,PowerAdmin`) |
| `POST /api/imports` | nowy, jedyny endpoint ręcznego importu: `{ environment, company, mode, from?, to?, dryRun }` (`Admin,PowerAdmin`) |
| `GET /api/imports/history?company=&take=` | nowy: ostatnie uruchomienia |
| `GET /api/bank-status` | nowy: status banków i IFS (z cache, `?refresh=true` wymusza odświeżenie) |
| `POST /api/CurrencyRatesImport/current\|date` | zostają dla kompatybilności, ale delegują do usługi. `bankModule` jest ignorowany, a przy niezgodności z profilem zwracamy 400. Dostają `[Authorize(Roles = "Admin,PowerAdmin")]`. Oznaczone `[Obsolete]` w Swaggerze |
| `GET /api/import-options` | rozszerzony o `companyProfiles` |
| `GET /api/FxRate/csv*` | znika z UI. Backend: rekomendacja **usunąć** (jest tylko dla MNB i nikt z niego nie korzysta po zmianie UI). Do decyzji (pkt 9) |

## 6. Dashboard statusu (strona główna `/`)

Interfejs `IBankAvailabilityProbe` jest implementowany przez każdy importer:

```csharp
Task<BankAvailability> ProbeAsync(CancellationToken ct);
// Status: Up | Stale | Down; HttpStatus; LatencyMs; LastPublicationDate; ExpectedPublicationDate; Message; CheckedAtUtc
```

- **MNB:** `GetCurrentExchangeRates` (SOAP), data z `<Day date>`.
- **ECB:** `EXR/D.USD.EUR.SP00.A?lastNObservations=1`, ostatni `TIME_PERIOD`.
- **BNR:** `nbrfxrates.xml` (~2 KB), `PublishingDate`.
- **IFS CurrencyRates API:** dla każdego środowiska `currency-codes/{env}?company=<pierwszy profil>`.
- **Stale** = bank odpowiada, ale ostatnia publikacja jest starsza niż oczekiwana. Oczekiwany dzień to dzisiaj, gdy minęła godzina publikacji (MNB ~11:00, ECB ~16:00 CET, BNR ~13:00 EET), w przeciwnym razie poprzedni dzień roboczy. Godziny publikacji pochodzą z `BankModuleDefinition`.
- Probe **nie zapisuje snapshotów** XML/CSV do `logs/`. Dziś robi to każdy import, a dashboard zaśmieciłby katalog.
- Wynik trzymamy w `IMemoryCache` przez 5 minut. Front odpytuje co 60 s, a przycisk „Odśwież” wymusza ponowne sprawdzenie. Banki nie dostają więcej niż ~1 zapytania na 5 minut.

Układ strony:

1. **Pasek podsumowania:** „3/3 banki dostępne · IFS: PROD ✓ TEST ✓ SZKOL ✗”.
2. **Karta na każdy bank:** nazwa, kod, status (zielony / bursztynowy / czerwony), opóźnienie, data ostatniej publikacji, czas sprawdzenia, spółki przypisane do banku.
3. **Tabela spółek:** spółka → bank → ostatni import (data, status, liczba kursów OK/błędnych) → najbliższe uruchomienie z harmonogramu.

Technika: zostaje obecny stos (Razor + Tailwind CDN + Vue 3 CDN), bez nowych zależności.

## 7. Zakładka „Ręczny import” (`/import`)

Jeden formularz dla wszystkich spółek:

1. **Spółka:** lista z profili. Bank, waluta referencyjna i polityka `ValidFrom` są pokazane tylko do odczytu, z profilu.
2. **Środowisko:** tylko te dozwolone w profilu spółki.
3. **Tryb:** Bieżące / Na dzień / Zakres dat (zakres do np. 31 dni).
4. **„Podgląd”** (`dryRun: true`) pokazuje tabelę: waluta, kurs, jednostka, data kursu → `ValidFrom` w IFS, oraz listę walut spółki bez kursu w banku.
5. **„Importuj do IFS”** z potwierdzeniem; dla PROD potwierdzenie z wpisaniem kodu spółki. Wynik pokazujemy jako tabelę, a nie surowy JSON.
6. Pod formularzem: historia ostatnich 20 importów.

Konfiguracja profili: nowa zakładka **„Spółki”** (`/companies`, `Admin,PowerAdmin`), z edycją w tabeli i walidacją. Na stronie harmonogramu zamiast pola „Bank Module” wybiera się spółkę, a bank widać tylko do odczytu.

Nawigacja: **Dashboard · Ręczny import · Harmonogram · Spółki · Logi · Admin · About**.

## 8. Etapy i kolejność

| # | Etap | Pliki (główne) | Uwagi |
|---|---|---|---|
| 1 ✅ | **Moduł BNR** | `Infrastructure/BnrImporter.cs`, `BnrApiOptions.cs`, `BankModuleCatalog` (+`BnrCode`), DI w obu `Program.cs`, `appsettings*.json` (`BnrApi`) | Wybór feedu według dat: current → 10days → years (przy zakresie przez przełom roku dwa pliki). Snapshot XML jak w MNB/ECB. Wydanie samodzielne: BNR od razu pojawia się w obecnym UI |
| 2 | **Profile spółek + wspólna usługa** | `Core/Models/CompanyImportProfile.cs`, `Core/Interfaces/ICurrencyRatesImportService.cs`, `Infrastructure/CurrencyRatesImportService.cs`, `WorkerScheduleStore` (migracja), `Worker.cs`, `CurrencyRatesImportController.cs` | Najbardziej ryzykowny etap: Worker przechodzi na usługę. Klucz deduplikacji `Env\|Company` (bank wynika z profilu). Stan w `worker-run-state.json` migrujemy, żeby nie odpalił importu ponownie tego samego dnia |
| 3 | **API:** profile, imports, history, bank-status, `[Authorize]` | nowe kontrolery, `IBankAvailabilityProbe` w importerach | |
| 4 | **UI:** dashboard, ręczny import, spółki, harmonogram | `Views/Home/Index.cshtml` (przepisany), `Views/Import/Index.cshtml`, `Views/Companies/Index.cshtml`, `Views/WorkerSchedule/Index.cshtml`, `_Layout.cshtml` | Usunięcie kart CSV i starych formularzy |
| 5 | **Testy i porządki** | nowy projekt `MultiCountryFxImporter.Tests` (xUnit) | Parser BNR na zapisanych próbkach (current / 10days / year, multiplier, brak Cube), `ValidFromPolicy`, migracja profili, walidacja. README i `description.md` |
| 6 | **Uruchomienie SRL** | `worker-schedule.json` na serwerze | TEST: podgląd → import → kontrola w IFS przez księgowość RO → PROD |

Etap 1 można wdrożyć od razu i niezależnie (po dodaniu do `import-options` BNR da się wybrać w obecnym UI). Etapy 2–4 idą razem, bo UI zależy od profili.

## 9. Do decyzji przed etapem 2 / 6

1. **Kod spółki SRL w IFS** i środowiska, w których ma działać (czy SRL jest już w TEST/SZKOL?). Czy endpoint `currency-codes/{env}?company=…` zwraca dla niej listę walut z `convFactor`?
2. **`ValidFrom` dla SRL:** czy kurs BNR z dnia D ma obowiązywać w IFS od D, czy od następnego dnia roboczego? W rumuńskiej praktyce VAT stosuje się „ostatni kurs ogłoszony przez BNR przed datą wymagalności”. Decyzję potwierdza księgowość RO.
3. **Typ kursu (`CurrencyType`) i `cTableNo`** w IFS dla SRL: czy też `1` / `BNR`?
4. **Godzina harmonogramu SRL:** po 12:15 czasu PL (publikacja BNR ok. 12:00 PL). Proponuję 12:30.
5. **Endpointy CSV (`/api/FxRate/csv*`):** usunąć z backendu (rekomendacja) czy tylko z UI?
6. **Historia importów:** plik JSON (proste, spójne z obecnym stylem) czy tabela w `auth.db` / SQLite (lepsze zapytania)? Rekomendacja: SQLite, bo baza i EF już są.

## 10. Ryzyka

- **Zmiana adresów BNR** (już raz się zmieniły). Mitygacja: URL w konfiguracji i dashboard pokazujący `Down`.
- **Migracja harmonogramu na produkcji** (`worker-schedule.json` nie jest w repo). Mitygacja: automatyczna migracja z backupem pliku (`.bak`) przy pierwszym zapisie i test na kopii produkcyjnego pliku.
- **Podwójny import w dniu wdrożenia** po zmianie klucza deduplikacji. Mitygacja: migracja kluczy w `worker-run-state.json`.
- **Rumuńskie święta:** import „na dzień” bez publikacji zwraca czytelny komunikat z datą ostatniej publikacji, a nie ogólne „No matching rates”.
