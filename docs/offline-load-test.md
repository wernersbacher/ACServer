# Offline single-driver load test

Run this from the checkout in PowerShell 7 with the repository's .NET SDK and NuGet packages already installed locally.

```powershell
pwsh -NoProfile -File dev/offline-load-test.ps1
```

The runner builds from the local NuGet cache, starts AssettoServer in a temporary directory, runs one driver for 300 seconds at 18 Hz, and stops its server process. It prints the directory containing the configuration and server logs. `-DurationSeconds 10` runs a short smoke test. The ports used are TCP/UDP 19600, HTTP 19601, and UDP plugin 19602–19603, all on `127.0.0.1`. The fixture's car and track files are synthetic. They exercise server-side checksum validation without requiring an Assetto Corsa installation.

`--offline` binds the server to IPv4 loopback, skips the IP geolocation lookup and remote track-parameter download, and disables the Steward HTTP bridge. An offline config must use `REGISTER_TO_LOBBY=0`, `UseSteamAuth: false`, an empty plugin list, no Loki sink, and no explicitly enabled UPnP. A configured UDP plugin destination must also be on loopback.

The bot discovers the local TCP and UDP ports via `/INFO` and uses the server's advertised send rate. It checksums the fixture files, joins with protocol 202, negotiates the CSP custom position update path, answers the CSP handshake with version 3424 where requested, and responds to pings. The stationary test position is verified independently on the UDP plugin feed used by the ACPitwall live map. The run reports sent positions, actual send rate, received packets and observed positions. An early disconnect or a missing UDP plugin position fails the run.

For a local test with installed Assetto Corsa content, start `AssettoServer --offline` from the directory with your `cfg`, `content` and `system` directories, then run `AssettoServer.LoadTest --http-port <port> --content <local AC root>`. This profile expects an empty server password and a CSP configuration without required WeatherFX. If the track has no local `cfg/data_track_params.ini` entry, supply the parameters locally or set `IgnoreConfigurationErrors.MissingTrackParams` for the test. The bot uses a fixed local test identity and position. Driving physics, app telemetry, laps, and a graphical client are outside this smoke test.
