## What this changes

<!-- One or two sentences. Link the issue it fixes, if any: Fixes #123 -->

## Why

## How it was tested

<!-- Unit tests added or changed, and for app-side changes what you tried in the running app
(Windows version, provider and model, app you controlled). -->

## Checklist

- [ ] `dotnet build Freefall.sln -c Release` succeeds with no new warnings
- [ ] `dotnet run --project tests/FreefallCore.Tests -c Release --no-build` passes
- [ ] New FreefallCore behavior has coverage with offline tests and synthetic data
- [ ] No API key, token or personal data is printed, logged, committed or visible in screenshots
- [ ] Safety behavior (confirmations, risk gate, password fields) is unchanged, or the change is explained above
- [ ] README, `docs/` and `CHANGELOG.md` are updated where users or contributors would notice
