# Contributing to Parley

Open an issue for bugs or proposed changes. Use a disposable vault with synthetic notes for reproductions; never attach private vault data, tokens, or unredacted logs. See [SECURITY.md](SECURITY.md) for vulnerabilities.

Install the .NET SDK selected by [`global.json`](global.json), Node.js 22, and PowerShell 7. From the repository root:

```powershell
npm --prefix src/plugin ci
npm --prefix src/plugin test
npm --prefix src/plugin run build
dotnet build Parley.slnx
dotnet test tests/Daemon.UnitTests/Daemon.UnitTests.csproj
```

Run `dotnet test tests/Daemon.IntegrationTests/Daemon.IntegrationTests.csproj` on Windows for the daemon integration suite. Run `dotnet test tests/Daemon.PosixIntegrationTests/Daemon.PosixIntegrationTests.csproj` on Linux with Docker for the POSIX terminal suite.

For an Obsidian check, install a local package into a disposable vault. In your pull request, describe the change, link the issue if there is one, and list the checks and platforms you actually tried.
