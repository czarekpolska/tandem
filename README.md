# ConnectToPC

Łączy iPhone'a z Windowsem: pliki, wspólny schowek, a później kamerka i powiadomienia.

## Jak to działa
- **Windows** (`windows/`) – aplikacja w zasobniku obok zegara. Nasłuchuje w sieci lokalnej na porcie `47821`.
- **iPhone** (`ios/`) – łączy się z PC. Parowanie przez kod QR z adresem komputera i tajnym kluczem.
- Każde zapytanie do PC musi mieć nagłówek `X-ConnectToPC-Token` z kluczem z kodu QR.

## Windows – uruchomienie
```powershell
dotnet run --project windows\ConnectToPC.Windows
```
Przy pierwszym starcie Windows zapyta o zgodę zapory – zaznacz **sieci prywatne** i kliknij „Zezwól”.
Ustawienia i klucz: `%APPDATA%\ConnectToPC\config.json`.

## iPhone – build
1. Codemagic → projekt z tym repozytorium → workflow **ios-unsigned** → *Start new build*.
2. Pobierz `ConnectToPC.ipa` z artefaktów.
3. Zainstaluj przez Sideloadly.
4. Przy pierwszym połączeniu iPhone zapyta o dostęp do **sieci lokalnej** – zezwól.

## API (PC)
| Metoda | Ścieżka | Opis |
|---|---|---|
| POST | `/api/hello` | `{ deviceName }` → `{ pcName, version }`, sprawdzenie połączenia |
