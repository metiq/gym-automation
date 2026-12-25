# Contributing

## Never share real data

Issues, pull requests, tests and logs must not contain credentials, tokens, member names or contact details, or a gym's real visit counts and prices. Use made-up values such as `Test Member` and `member@example.com`. Do not attach raw portal responses, `.env` or token files.

If you find a security problem, or committed credentials or member data, report it privately to the maintainers instead of opening a public issue.

## Changes

- `dotnet build` and `dotnet test` must pass. Warnings are errors, and every public member of the library packages needs an XML doc comment.
- Providers stay read-only: login and list requests only.
- Every provider must pass `ConnectorContract.VerifyAsync` from `GymAutomation.Testing`.
- Unit tests use `FakePartnerHttp` and never call a portal. Never test a wrong password against a real account; it may be locked.

## Adding a partner

A provider can live in your own repository and needs no change here. See "Writing your own provider" in the [README](README.md).
