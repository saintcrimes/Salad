# Contributing to Salad

Install the .NET 10 SDK and Git. From the repository root, run the following on a topic branch.

```sh
dotnet restore
dotnet build -c Release --no-restore
dotnet test -c Release --no-build
```

Read AGENTS.md before making architectural changes. Keep the domain independent of storage, process execution and terminal output. Pass cancellation tokens through I/O, keep Git and provider arguments separate, and write integration tests in temporary repositories. Tests use the built-in fake provider.

Open a pull request describing the user-visible change, recovery behavior and verification commands. Identify the operating systems exercised and any live provider charges a reviewer would incur. Include regression tests for scheduler, file-scope and persistence changes. Keep provider output and credentials out of issues and fixtures.

CI checks the commit for whitespace errors, installs SDK 10.0.405 and installs the resulting tool using the local package source. An installed-tool smoke test runs the three-task demo and reads back each task's patch on all three matrix platforms. The build targets .NET 10 throughout.

Before public release, the maintainer should confirm private reporting channels and check the product name for trademark conflicts.
