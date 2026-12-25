`gym-automation` is a command-line tool that reads member check-ins from the Sportmaster and FitKit partner portals. It is unofficial and read-only. .NET does not need to be installed.

## Download

| System | File |
|---|---|
| **Windows 10/11 (64-bit)** | `gym-automation-…-win-x64.zip` |
| Linux (64-bit), experimental | `gym-automation-…-linux-x64.tar.gz` |
| macOS Apple silicon, experimental | `gym-automation-…-osx-arm64.tar.gz` |
| macOS Intel, experimental | `gym-automation-…-osx-x64.tar.gz` |

`SHA256SUMS.txt` lists the checksums of all files.

## Use

1. Unpack the download and open a terminal in that folder. Double-clicking the program only flashes a window.
2. Copy `.env.example` to `.env` and fill in your partner accounts.
3. Run `.\gym-automation auth check --env-file .env`, then for example `.\gym-automation checkins --yesterday --env-file .env`. On Linux and macOS, write `./gym-automation`.

The programs are not code-signed. Windows SmartScreen may ask you to confirm the first run (**More info → Run anyway**). On macOS you may need `xattr -d com.apple.quarantine gym-automation` first.

