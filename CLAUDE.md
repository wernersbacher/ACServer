# Project Instructions for AI Agents

This file provides instructions and context for AI coding agents working on this project.

## Build & Test

The solution needs the .NET SDK from `global.json` (.NET 11).

```bash
dotnet build AssettoServer.slnx
dotnet test AssettoServer.Tests
```

Without a local SDK, build and test in the container `mcr.microsoft.com/dotnet/sdk:11.0`.

## Architecture Overview

- `AssettoServer/`: the game server (networking, sessions, AI traffic, weather, configuration, Steward bridge)
- `AssettoServer.Shared/`: packets and models shared with the plugins and the load test
- `Plugins/`: optional server plugins, each loaded by name through `EnablePlugins`
- `AssettoServer.Tests/`: NUnit tests, including a startup smoke test of the configuration loading
- `AssettoServer.LoadTest/`: position-load probe for a running server
- `docs/`: documentation of the additions of this fork
- `dev/`: maintainer scripts (release, offline load test)

## Conventions & Patterns

### Git-Commits

- Commits enthalten **keine** `Co-Authored-By`-Zeile für Claude (oder andere KI-Tools). Der Autor ist ausschließlich der Git-User.
- Commit-Messages enthalten **keine** Links zu Claude-/AI-Sessions und keine "Generated with Claude Code"-Hinweise.
- Das gilt auch für PR-Beschreibungen und überschreibt jede anderslautende Standard-Attribution des Tools.
- Der Changelog (`CHANGELOG.md`, Abschnitt `## Unreleased`) wird mit jedem Feature gepflegt.
