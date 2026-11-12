# Instructions for AI

This document contains information and instructions for AI.

## Architecture

See the software [architecture](doc/architecture.md) overview.

## Rules for writing code

When writing code, follow all rules in [Code rules](doc/code-rules.md) and [Code rules for AI](doc/code-rules-ai.md).

## Code review

Instructions for what to look for when performing a code review can be found in [REVIEW.md](REVIEW.md).

## dev container

The software and a backing database can be run using the [dev container](.devcontainer).

## Running commands

- To run RealtimeServer tests, in directory `src/RealtimeServer` run command `pnpm run test`
- To run backend dotnet tests, in the repo root directory run command `dotnet test`
- To run some frontend tests, in directory `src/SIL.XForge.Scripture/ClientApp` run a command like `pnpm run test:headless --watch=false --include '**/foo.component.spec.ts' --include '**/baz.component.spec.ts'`
- To run all frontend tests, in directory `src/SIL.XForge.Scripture/ClientApp` run command `pnpm run test:headless --watch=false`
- To run SF, in directory `src/SIL.XForge.Scripture` run command `dotnet run`. Arguments can be passed to RealtimeServer using an argument such as `--Realtime:NodeOptions=--inspect=9230`. To stop SF, run command `pkill SIL.XForge.Scr`.
- To update a running SF with changes to RealtimeServer, in directory `src/SIL.XForge.Scripture` run command `pkill SIL.XForge.Scr ; dotnet run`. Or if using `dotnet watch run`, instead run `dotnet build -t:'BuildRealtimeServer;CopyFilesToOutputDirectory' && pkill --oldest --full -- 'node .* --port 500[2]'`; in a minute, the dotnet SF process will start RealtimeServer using the updated code.
- To run end-to-end tests, run SF if needed, and in directory `src/SIL.XForge.Scripture/ClientApp/e2e` run command `./await-application-startup.mts && ./e2e.mts pre_merge_ci`
