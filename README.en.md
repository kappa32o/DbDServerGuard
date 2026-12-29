<p align="right"><a href="README.md">日本語</a> ・ <a href="README.ko.md">한국어</a></p>

# DbDServerGuard

A Windows tool that makes Dead by Daylight more likely to match you on the server regions you choose. It also shows which region you are actually connected to.

<p align="center">
  <a href="https://github.com/kappa32o/DbDServerGuard/releases/latest/download/DbDServerGuard-win-x64.zip"><img src="docs/images/download-windows.en.svg" alt="Download for Windows" width="360"></a><br>
  <sub>Windows 10 / 11 (64-bit) · Free · About 100 MB</sub>
</p>

This is an unofficial tool, not made, endorsed, or supported by Behaviour Interactive. We have not found an official statement that allows or forbids choosing regions through the `hosts` file, so read the [game's EULA](https://deadbydaylight.com/eula) and decide for yourself whether to use it.

## How it works

Before matchmaking, the game measures its ping to each AWS GameLift region. DbDServerGuard edits the Windows `hosts` file so that only the regions you allow can be measured. It does not modify the game or block match traffic. This makes other regions less likely, but it cannot guarantee where you are matched.

## Choosing your region

The English version does not assume which country you live in.

- **Nearest server**: on first use, the app measures the ping to every region in its list and suggests the nearest one. You confirm or change it.
- **Nearest + next nearest**: also allows a second region, for times when queues are long.
- **Pick it yourself**: change both regions at any time with **Change preferred servers** in the **Settings & Diagnostics** tab, for example to play with friends in another part of the world. The app restarts to apply the change. You can also tick any combination of regions in the list.
- **Turn off**: removes the restriction and restores the `hosts` file.

Your display language and your region are separate settings. If you use a VPN, measure again after connecting or disconnecting, because the nearest region may change. If some regions could not be measured, the app tells you so instead of guessing.

## Other features

- Shows the connected region and an estimated ping, with an optional overlay while you are in a lobby.
- Warns you before the match starts if the lobby is outside your allowed regions or the ping is unusually high.
- Can ask which mode to use when the game starts, and turns the restriction off when the game closes.
- Keeps a match history on your PC only.
- Shows region status and queue times from Dead by Queue.

Region detection and ping are estimates and can be wrong, especially with a VPN or a game booster.

## Requirements

- 64-bit (x64) Windows 10 version 1607 or later, or Windows 11
- An IPv4 internet connection
- About 300 MB of free disk space
- Administrator approval for setup, updates, and removal only
- Borderless or windowed mode in the game if you want the overlay

The packaged version includes the .NET runtime.

## Setup

1. [Download the zip](https://github.com/kappa32o/DbDServerGuard/releases/latest/download/DbDServerGuard-win-x64.zip), right-click it, and select "Extract All". Run `DbDServerGuard.exe` from the extracted folder. Windows may show a warning because the app is not code-signed.
2. Select "Set up and start", then choose "Yes" on the Windows prompt (UAC).

The service runs as `LocalSystem` because editing `hosts` and monitoring connections need elevated rights. The app window itself runs with normal user rights.

**Closing the app, stopping the service, or restarting the PC does not by itself restore `hosts`.** Turn the restriction off in the app first.

## Network access

| Destination | Purpose |
|---|---|
| `ip-ranges.amazonaws.com` | AWS IP ranges, used to identify regions |
| `freeipapi.com`, `ipwho.is`, `get.geojs.io` | Location lookup for server IP addresses |
| `api.deadbyqueue.com` | Region status and queue times |
| `github.com` | Update checks (at startup and every 24 hours; can be turned off) and update downloads |
| `1.1.1.1`, `8.8.8.8` (UDP 53) and AWS GameLift (UDP 7770) | Ping measurement |

"Send feedback" in the app opens a page in your browser. The app only passes its version number.

## Feedback

Select "Send feedback" to the right of the tabs in the app. If you have a GitHub account, you can also [open an issue](https://github.com/kappa32o/DbDServerGuard/issues/new?template=request.en.yml). Issues are public, so leave out IP addresses and personal information.

Requests are summarized without names or contact details and published in the [request list](https://github.com/kappa32o/DbDServerGuard/issues?q=is%3Aissue%20sort%3Areactions-%2B1-desc). Labels show the status: Received, Considering, In progress, Done, or Not planned.

To vote, add 👍 to the first post of a request (GitHub account needed). The list is sorted by 👍. Completed requests appear in the [changelog](CHANGELOG.md) (Japanese).

Code changes (pull requests) are not accepted. See [CONTRIBUTING.md](CONTRIBUTING.en.md). Report vulnerabilities [privately](SECURITY.en.md), not in an issue.

## Building from source

You need Windows and the .NET 10 SDK.

```powershell
dotnet build DbDServerGuard.sln -c Release
dotnet run --project tests/DbDServerGuard.Tests -c Release
```

## Terms of use

The app is free to use. kappa32o holds the copyright to the source code. Modifying or redistributing it is not permitted, except as allowed by the GitHub Terms of Service.
