# Tandem

Tandem łączy iPhone'a z komputerem z Windowsem w domowej sieci Wi-Fi – bez chmury i bez konta. Kabel nie jest potrzebny, ale gdy podłączysz iPhone'a przez USB i włączysz Hotspot osobisty, Tandem sam przejdzie na kabel.

- **Schowek** – to, co skopiujesz na iPhonie, możesz wkleić na PC (i odwrotnie); wspólna historia schowka.
- **Pliki i zdjęcia** – wysyłanie w obie strony; Live Photo jako Motion Photo albo zdjęcie + film; HEIC → JPG.
- **Galeria na PC** – cała galeria iPhone'a w oknie na komputerze: podgląd, filmy, przeciąganie zdjęć na pulpit.
- **Kontakty na PC** – przeglądanie kontaktów ze zdjęciami.
- **Kamera** – iPhone jako kamerka internetowa „Tandem Camera” (Zoom, Teams, Discord, OBS…).
- **Ekran iPhone'a na PC** – klonowanie ekranu (AirPlay) z dźwiękiem, np. do udostępnienia na Discordzie.
- **Skróty** – „stuknij dwa razy w tył iPhone'a” = schowek na PC; „Udostępnij → Wyślij plik na PC”.

Wszystko działa tylko w sieci lokalnej – dane nie wychodzą poza Twój dom.

## Instalacja

**Windows 11** (kamerka „Tandem Camera” nie działa w Windows 10)
1. Pobierz [TandemSetup.exe](https://github.com/czarekpolska/tandem/releases/download/windows/TandemSetup.exe) i uruchom. Kolejne wersje zainstalujesz z samego Tandem (Ustawienia → O programie → Aktualizuj).
2. Przy pierwszym starcie Windows zapyta o zaporę – zaznacz tylko **sieci prywatne** i kliknij „Zezwól”.

**iPhone (iOS 16+)** – aplikacji nie ma w App Store, instaluje się ją samemu:
1. Pobierz [Tandem.ipa](https://github.com/czarekpolska/tandem/releases/download/ios/Tandem.ipa).
2. Zainstaluj przez [Sideloadly](https://sideloadly.io/) swoim Apple ID (darmowe konto: aplikację trzeba odświeżać co 7 dni).
3. Otwórz Tandem i zeskanuj kod QR z okna Tandem na komputerze.

## Bezpieczeństwo i prywatność

- Komputer i iPhone parują się kodem QR, który zawiera losowy, 256-bitowy klucz. Każde zapytanie do komputera musi go mieć – bez niego serwer odpowiada „401”.
- Serwer działa tylko w sieci lokalnej (port `47821`). Nie wystawiaj go do internetu (bez przekierowania portów na routerze).
- **Połączenie jest szyfrowane (TLS).** Komputer tworzy własny certyfikat (`%APPDATA%\Tandem\tls.pfx`, zaszyfrowany kontem Windows), a jego odcisk SHA-256 jest w kodzie QR. iPhone łączy się tylko z komputerem, który ma dokładnie ten certyfikat – podsłuch ani podszycie się pod PC w tej samej sieci nic nie dadzą.
- **Aktualizacje:** Tandem na PC sprawdza wydania w tym repozytorium (Ustawienia → O programie → Aktualizuj), sprawdza sumę SHA-256 i podpis instalatora certyfikatem Tandem, zanim go uruchomi. Instalator dodaje publiczny certyfikat podpisu (`windows/signing/tandem-code.cer`, tylko do podpisu kodu) do zaufanych na komputerze, żeby okno administratora pokazywało wydawcę „Tandem”; odinstalowanie go usuwa.
- Klonowanie ekranu (AirPlay) widzą wszystkie urządzenia Apple w tej samej sieci, tak jak Apple TV. Możesz je wyłączyć w Tandem → Ekran.
- Hasła z menedżerów haseł nie trafiają do wspólnego schowka.
- Ustawienia i klucz parowania: `%APPDATA%\Tandem\config.json`. Ponowne parowanie tworzy nowy klucz.

Znalazłeś problem z bezpieczeństwem? Zgłoś go przez zakładkę **Security → Report a vulnerability** w tym repozytorium (nie w publicznym zgłoszeniu).

## Budowanie ze źródeł

- **Windows:** .NET 11 SDK → `dotnet build windows/Tandem.Windows -c Release`. Kamera i dekoder (`native/TandemCam`, C++) budują się w Visual Studio 2022 (MSVC).
- **iOS:** [XcodeGen](https://github.com/yonaskolb/XcodeGen) → `cd ios && xcodegen generate`, potem Xcode.
- Gotowe paczki budują GitHub Actions (`.github/workflows`) po każdej zmianie – wyniki trafiają do Releases.

Wersja obu aplikacji jest w pliku `VERSION`.

## Licencja i podziękowania

Tandem jest udostępniony na licencji **GNU GPL v3** (plik [LICENSE](LICENSE)).

Zegar na telefonie w oknie na PC używa krojów Inter, Nunito, Source Serif 4 i Oswald na licencji SIL Open Font License 1.1 ([treść](windows/Tandem.Windows/Assets/Clock/OFL.txt)).

Korzysta z:
- [UxPlay](https://github.com/FDH2/UxPlay) – `playfair` (GPL-3.0, `native/TandemCam/playfair`) i opis protokołu AirPlay; `fairplay_v2` (LGPL-2.1) przeniesione do C#,
- [VCamSample](https://github.com/smourier/VCamSample) – wirtualna kamera Media Foundation (MIT, `native/TandemCam/LICENSE-VCamSample.txt`),
- [fdk-aac](https://github.com/mstorsjo/fdk-aac) – dekoder dźwięku AAC-ELD (Fraunhofer FDK AAC License),
- [BouncyCastle](https://www.bouncycastle.org/) i [NAudio](https://github.com/naudio/NAudio).

Tandem nie jest związany z Apple ani Microsoftem. iPhone, AirPlay i Live Photo są znakami towarowymi Apple Inc.
