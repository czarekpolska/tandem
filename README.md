# Tandem

Łączy iPhone'a z Windowsem: pliki, wspólny schowek, a później kamerka i powiadomienia.

## Jak to działa
- **Windows** (`windows/`) – aplikacja w zasobniku obok zegara. Nasłuchuje w sieci lokalnej na porcie `47821`.
- **iPhone** (`ios/`) – łączy się z PC. Parowanie przez kod QR z adresem komputera i tajnym kluczem.
- Każde zapytanie do PC musi mieć nagłówek `X-Tandem-Token` z kluczem z kodu QR.

## Windows – uruchomienie
```powershell
dotnet run --project windows\Tandem.Windows
```
Przy pierwszym starcie Windows zapyta o zgodę zapory – zaznacz **sieci prywatne** i kliknij „Zezwól”.
Ustawienia i klucz: `%APPDATA%\Tandem\config.json`.

## iPhone – build
1. Codemagic → projekt z tym repozytorium → workflow **ios-unsigned** → *Start new build*.
2. Pobierz `Tandem.ipa` z artefaktów.
3. Zainstaluj przez Sideloadly.
4. Przy pierwszym połączeniu iPhone zapyta o dostęp do **sieci lokalnej** – zezwól.

## API (PC)
| Metoda | Ścieżka | Opis |
|---|---|---|
| POST | `/api/hello` | `{ deviceName }` → `{ pcName, version }`, sprawdzenie połączenia |
| GET | `/api/clipboard` | `{ id, text, source, updatedAt }` albo `204` (pusto / udostępnianie wyłączone) |
| POST | `/api/clipboard` | `{ text }` → wstawia tekst do schowka Windowsa |

| GET | `/api/ping` | szybkie sprawdzenie adresu |
| POST | `/api/files` | surowe bajty pliku, nazwa w `X-Tandem-Filename` (URL-encoded) → zapis w folderze z ustawień |
| GET | `/api/outbox` | pliki czekające na telefon: `[{ id, name, size, addedAt }]` |
| GET | `/api/outbox/{id}` | pobranie pliku (obsługuje Range) |
| DELETE | `/api/outbox/{id}` | usunięcie z kolejki (oryginał na PC zostaje) |
| POST | `/api/local/send` | tylko z localhost: `{ paths }` – drugie uruchomienie (`Tandem.exe --send …`) przekazuje pliki |

`source`: `pc` – skopiowane na komputerze, `phone` – przysłane z telefonu (telefon nie wstawia go sobie z powrotem).
Hasła z menedżerów haseł (format `ExcludeClipboardContentFromMonitorProcessing`) nie są udostępniane.
