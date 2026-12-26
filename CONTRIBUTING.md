# Contributing to truestep-record

Thanks for your interest. truestep-record is pre-alpha; issues and small pull requests are welcome. For larger changes —
especially anything that changes what is recorded or the event schema — please open an issue first.

## Build and test

- .NET SDK 10.0.115 or later (`global.json`); everything builds and tests on Linux, macOS and Windows
  (tests that need Windows are skipped elsewhere):

  ```sh
  dotnet build truestep-record.slnx
  dotnet test truestep-record.slnx
  ```

- Browser extension (Node.js 23.6 or later):

  ```sh
  cd browser-extension
  npm ci
  npm run typecheck && npm test && npm run build
  ```

CI runs the same commands on every pull request.

## Ground rules

- **Privacy first.** truestep-record observes; it never acts on other applications (see `BannedSymbols.txt`), never takes
  screenshots and never records typed text outside the time-boxed value window. A change that records more must say
  so in [docs/privacy.md](docs/privacy.md) and in the pull request.
- **Schema.** Changes to events go through `src/Truestep.Record.Schema`, `schema/truestep-record-event.schema.json` and
  [docs/event-schema.md](docs/event-schema.md) together; the tests check that they agree.
- **Golden files.** Text output is golden-tested. To accept an intended change run
  `TRUESTEP_RECORD_UPDATE_GOLDEN=1 dotnet test` and review the diff of the golden files.
- **Test data is synthetic.** Never commit real recordings, screen text, names, e-mail addresses or file paths from a
  real PC; use `example.com` and made-up applications such as `SampleOrderApp.exe`.
- **Dependencies.** A new or upgraded package needs its license added to
  [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
- Product code builds with warnings as errors; keep the `.editorconfig` style.

## Reporting security issues

Please do not open public issues for vulnerabilities; see [SECURITY.md](SECURITY.md).

## License

By contributing you agree that your contribution is licensed under the [MIT License](LICENSE).
