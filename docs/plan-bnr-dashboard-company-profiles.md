# Plan wdrożenia: bank BNR (Rumunia), profile importu spółek, dashboard statusu banków, ręczny import

Status: **etapy 1–5 zrobione**, etap 6 (uruchomienie SRL) w toku: zablokowany przez IFS TEST, zob. pkt 12 · data: 2026-11-27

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
      "company": "SRL",
      "displayName": "… SRL (RO)",
      "bankModule": "BNR",
      "refCurrencyCode": "RON",
      "currencyType": "1",
      "defaultDirectCurrencyRateRound": 4,
      "cTableNo": "BNR",
      "validFromPolicy": "NextDay",
      "environments": ["TEST"],
      "enabled": true
    }
  ],
  "workerSchedule": {
    "environments": [
      { "environment": "TEST", "company": "KFT", "runAtLocalTime": "12:05:00" },
      { "environment": "TEST", "company": "SRL", "runAtLocalTime": "12:30:00" }
    ]
  }
}
```

Zasady:

- **Jedna spółka → jeden bank.** Bank zawsze wynika z profilu. `bankModule` w wpisie harmonogramu staje się przestarzały: przy odczycie jest ignorowany (lub, przy niezgodności z profilem, zgłaszany jako błąd walidacji), a przy zapisie usuwany.
- Brak profilu = **błąd** („Spółka X nie ma przypisanego banku”), a nie ciche użycie MNB.
- `refCurrencyCode`, `cTableNo` i zaokrąglenie mają wartości domyślne z `BankModuleDefinition`, a profil może je nadpisać.
- ~~`validFromPolicy`~~ – **usunięte (decyzja 2026-11-27):** data kursu idzie do IFS bez przesunięć; IFS stosuje własne reguły księgowe dat.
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
| 2 ✅ | **Profile spółek + wspólna usługa** | `Core/Models/CompanyImportProfile.cs`, `Core/Interfaces/ICurrencyRatesImportService.cs`, `Infrastructure/CurrencyRatesImportService.cs`, `WorkerScheduleStore` (migracja), `Worker.cs`, `CurrencyRatesImportController.cs` | Najbardziej ryzykowny etap: Worker przechodzi na usługę. Klucz deduplikacji `Env\|Company` (bank wynika z profilu). Stan w `worker-run-state.json` migrujemy, żeby nie odpalił importu ponownie tego samego dnia |
| 3 ✅ | **API:** profile, imports, history, bank-status, `[Authorize]` | nowe kontrolery, `IBankAvailabilityProbe` w importerach | |
| 4 ✅ | **UI:** dashboard, ręczny import, spółki, harmonogram | `Views/Home/Index.cshtml` (przepisany), `Views/Import/Index.cshtml`, `Views/Companies/Index.cshtml`, `Views/WorkerSchedule/Index.cshtml`, `_Layout.cshtml` | Usunięcie kart CSV i starych formularzy |
| 5 ✅ | **Testy i porządki** | nowy projekt `MultiCountryFxImporter.Tests` (xUnit) | Parser BNR na zapisanych próbkach (current / 10days / year, multiplier, brak Cube), `ValidFromPolicy`, migracja profili, walidacja. README i `description.md` |
| 6 | **Uruchomienie SRL** | `worker-schedule.json` na serwerze | TEST: podgląd → import → kontrola w IFS przez księgowość RO → PROD |

Etap 1 można wdrożyć od razu i niezależnie (po dodaniu do `import-options` BNR da się wybrać w obecnym UI). Etapy 2–4 idą razem, bo UI zależy od profili.

## 9. Do decyzji przed etapem 2 / 6

1. ✅ **Kod spółki: `SRL`.** Do potwierdzenia: środowiska i czy endpoint `currency-codes` zwraca dla niej waluty. Pierwotne pytanie: **Kod spółki SRL w IFS** i środowiska, w których ma działać (czy SRL jest już w TEST/SZKOL?). Czy endpoint `currency-codes/{env}?company=…` zwraca dla niej listę walut z `convFactor`?
2. ✅ **`ValidFrom` = data kursu, bez przesunięć** (decyzja 2026-11-27, zastępuje wcześniejsze D+1), zob. pkt 11. Pierwotne pytanie: **`ValidFrom` dla SRL:** czy kurs BNR z dnia D ma obowiązywać w IFS od D, czy od następnego dnia roboczego? W rumuńskiej praktyce VAT stosuje się „ostatni kurs ogłoszony przez BNR przed datą wymagalności”. Decyzję potwierdza księgowość RO.
3. **Typ kursu (`CurrencyType`) i `cTableNo`** w IFS dla SRL: czy też `1` / `BNR`?
4. **Godzina harmonogramu SRL:** po 12:15 czasu PL (publikacja BNR ok. 12:00 PL). Proponuję 12:30.
5. **Endpointy CSV (`/api/FxRate/csv*`):** usunąć z backendu (rekomendacja) czy tylko z UI?
6. **Historia importów:** plik JSON (proste, spójne z obecnym stylem) czy tabela w `auth.db` / SQLite (lepsze zapytania)? Rekomendacja: SQLite, bo baza i EF już są.

## 10. Ryzyka

- **Zmiana adresów BNR** (już raz się zmieniły). Mitygacja: URL w konfiguracji i dashboard pokazujący `Down`.
- **Migracja harmonogramu na produkcji** (`worker-schedule.json` nie jest w repo). Mitygacja: automatyczna migracja z backupem pliku (`.bak`) przy pierwszym zapisie i test na kopii produkcyjnego pliku.
- **Podwójny import w dniu wdrożenia** po zmianie klucza deduplikacji. Mitygacja: migracja kluczy w `worker-run-state.json`.
- **Rumuńskie święta:** import „na dzień” bez publikacji zwraca czytelny komunikat z datą ostatniej publikacji, a nie ogólne „No matching rates”.

## 11. Kiedy obowiązuje kurs BNR w Rumunii (ustalenia, 2026-11-27)

> **Decyzja (2026-11-27, później): przesuwanie dat zostało usunięte.** Importer wysyła do IFS kurs z jego datą (`ValidFrom` = data
> kursu BNR/MNB/ECB). IFS ma własne reguły, który kurs stosować do jakiej daty operacji. Poniższa analiza przepisów zostaje jako
> materiał dla konfiguracji IFS. Kursy SRL zaimportowane wcześniej z przesunięciem D+1 (TEST, SZKOL) trzeba poprawić w IFS (pkt 12).

Źródła przeczytane w oryginale:
- **Codul fiscal** (Legea 227/2015) i **Norme metodologice** (HG 1/2016): wersja skonsolidowana na ANAF `Cod_fiscal_norme_2023.htm`, stan na Legea 204/2026 i HG 602/2025;
- **OMFP 1802/2014**: PDF z ANAF.

**VAT: jednoznacznie D+1.**
- Codul fiscal, art. 290 alin. (2): przy podstawie opodatkowania w walucie stosuje się *„ultimul curs de schimb comunicat de Banca Națională a României […] valabil la data la care intervine exigibilitatea taxei”*.
- Norme metodologice, pkt 35 alin. (1): *„prin ultimul curs de schimb comunicat de Banca Națională a României se înțelege cursul de schimb comunicat de respectiva bancă în ziua anterioară și care este valabil pentru operațiunile care se vor desfășura în ziua următoare”*.
- → Kurs opublikowany przez BNR w dniu D (ok. 13:00) obowiązuje dla operacji z dnia **D+1**. Dla operacji z soboty, niedzieli i poniedziałku obowiązuje ostatni ogłoszony kurs, czyli piątkowy.

**Księgowość (OMFP 1802/2014): ta sama zasada.**
- pkt 319: transakcję w walucie ujmuje się *„la cursul de schimb valutar, comunicat de Banca Națională a României, de la data efectuării operațiunii”*. Sam ten zapis nie mówi, czy chodzi o kurs ogłoszony w dniu D, czy dla dnia D.
- pkt 325 alin. (2) lit. a): dla transakcji z ostatniego dnia miesiąca stosuje się *„cursul de schimb al pieței valutare, comunicat de BNR, din ultima zi bancară anterioară operațiunii”*. To jest kurs z poprzedniego dnia roboczego, zgodnie z regułą VAT.
- Codul fiscal art. 11 alin. (4) (podatek dochodowy) mówi o kursie *„valabil pentru datele respective”* (ważnym dla danej daty).
- → Jedna tabela kursów w IFS z `ValidFrom = D+1` jest spójna z VAT i z praktyką księgową.

**Wyjątek: wycena na koniec miesiąca.**
- pkt 325 alin. (1) i (2) lit. b): należności, zobowiązania i środki pieniężne w walucie wycenia się po kursie *„din ultima zi bancară a lunii în cauză”*, czyli po kursie **ogłoszonym** w ostatnim dniu roboczym miesiąca.
- Przy `NextDay` ten kurs ma w IFS `ValidFrom` = 1. dzień kolejnego miesiąca. Rewaluacja w IFS uruchomiona z datą ostatniego dnia miesiąca weźmie więc kurs **z dnia poprzedniego**, a nie wymagany.
- **Do ustalenia z księgowością RO / konsultantem IFS** (jedno z trzech):
  - rewaluację uruchamiać z datą 1. dnia kolejnego miesiąca;
  - albo osobny typ kursu (`CurrencyType`) do wyceny, importowany z `SameDay`;
  - albo kurs wyceny wprowadzać ręcznie.

**Decyzja w systemie (nieaktualna – zob. notę na początku punktu):** profil `SRL` → bank `BNR`, `validFromPolicy = NextDay`. Polityka `NextDay` przesuwa datę o dzień **kalendarzowy**, a nie o dzień roboczy, żeby transakcje weekendowe dostały kurs piątkowy.
- Rumuńskie święta nie wymagają obsługi: kurs obowiązuje w IFS, dopóki nie zastąpi go następny.
- Przykład: kurs z poniedziałku przed świętem we wtorek obowiązuje od wtorku do dnia po kolejnej publikacji.

> Zastrzeżenie: to interpretacja przepisów przygotowana do wdrożenia, a nie opinia prawna. Przed uruchomieniem PROD potwierdzić z księgową / biegłym SRL, zwłaszcza kwestię wyceny na koniec miesiąca.

## 12. Etap 6: stan na 2026-11-27

Wszystkie poniższe sprawdzenia były tylko odczytem (`currency-codes`, `CurrencyRates/get`, BNR). Do IFS nic nie zapisano.

**Blokery**
1. **IFS TEST i SZKOL:** `GET /api/CurrencyRates/currency-codes/{TEST|SZKOL}` zwraca HTTP 500 („An error occurred while retrieving currency codes”) **dla każdej spółki, także KFT**. To awaria po stronie AJKCloudBridge/IFS TEST, niezwiązana z SRL. Do naprawy przed testowym importem.
2. **Wdrożenie nowej wersji na serwer** (`build_all.sh`) i dodanie profilu `SRL` w zakładce Companies na serwerze. Wykonuje administrator serwera.
3. **Import do PROD** dopiero po akceptacji księgowości RO (pkt 11) i wyraźnej zgodzie właściciela systemu.

**Konfiguracja SRL w IFS PROD (`currency-codes/PROD?company=SRL`)**
- 18 walut. `RON` to waluta referencyjna (pomijana). `ARS` i `MXV` nie występują w BNR, więc zostaną na liście brakujących.
- `EUR` ma `inverted: TRUE`, tak samo jak w KFT i BEL. Payload jest identyczny jak dla KFT (kurs bezpośredni), więc nie trzeba nic zmieniać.
- `CHF`, `DKK`, `NOK`, `SEK` mają `convFactor 100`, a BNR podaje je za 1 jednostkę. Importer przelicza je, np. CHF 5.8334 → 583.34 za 100.
- `decimalsInRate = 2` dla AUD, CHF, DKK, GBP, JPY, NOK, SEK. BNR publikuje 4 miejsca. IFS zaokrągli kurs bezpośredni, np. JPY 0.030555 → 0.03, czyli błąd ~2%. **Do decyzji księgowości RO:** zwiększyć `decimalsInRate` w IFS do co najmniej 4.

**Podgląd (dry-run) SRL, PROD, bieżący kurs BNR z 2026-11-27 → `ValidFrom` 2026-11-28 (`NextDay`):** 15 kursów, m.in.
EUR 5.3434/1, USD 4.8743/1, CHF 583.34/100, HUF 1.4442/100, JPY 3.0555/100, PLN 1.1967/1, GBP 6.3985/1.

**Znaleziony błąd w danych KFT (PROD), istniejący przed tymi zmianami**
- `GET CurrencyRates/get/KFT/1/NOK/2026-11-27/PROD`: `currencyRate 34.71`, `convFactor 100`, `directCurrencyRate 0.3471`. IFS przyjmuje więc **1 NOK = 0,35 HUF zamiast 34,71 HUF**. Tak samo SEK (33.05 przy `convFactor 100`).
- Przyczyna: MNB podaje NOK/SEK za 1 jednostkę, a stary kod wysyłał ten kurs z przelicznikiem 100 z IFS bez przeliczenia.
- JPY jest poprawny (MNB podaje go za 100).
- Nowa wersja (commit `53f4a94`, przeliczanie jednostek) wysyła 3471/100, czyli poprawnie.
- **Do decyzji:**
  - od kiedy dane są błędne;
  - czy ponownie zaimportować historyczne kursy NOK/SEK (tryb „Date range” w ręcznym imporcie, max 31 dni na raz);
  - czy księgowość HU musi skorygować transakcje w NOK/SEK.

