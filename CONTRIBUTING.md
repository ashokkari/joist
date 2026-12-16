# Contributing to Joist

Thanks for helping. Bug reports, questions and pull requests are all welcome.

## Reporting a bug

Open an issue with the package and version, the .NET version, what you expected, what happened, and the smallest code that shows it. For security problems, follow [SECURITY.md](SECURITY.md) instead.

## Proposing a feature

Open an issue before writing a large change, so we can agree on the design first. Joist packages stay small and focused: a feature fits when most users of the package would want it and it doesn't add a dependency.

## Pull requests

You need the .NET 8, 9, 10 and 11 SDKs or runtimes, because tests run on every target framework.

```bash
dotnet build
dotnet test
```

A pull request should:

- pass `dotnet test` on all four frameworks, with no new build warnings;
- add tests for new behavior and for fixed bugs;
- update the package's README when behavior or options change, with code samples that compile;
- add a line under an "Unreleased" heading at the top of [CHANGELOG.md](CHANGELOG.md), creating it if needed;
- keep public APIs documented with XML comments.

## License

By contributing, you agree that your contributions are licensed under the [MIT License](LICENSE).
