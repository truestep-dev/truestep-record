# Security policy

truestep-record records what happens on a user's own PC, so privacy and security bugs matter more than usual. Examples of
what we want to hear about:

- data recorded that the documentation says is never recorded (typed text, password fields, values outside the value
  window, content of applications or web sites that are not allowed);
- data leaving the PC, or readable by another user of the PC;
- weaknesses in the encryption at rest, the keyed hashes or the redaction;
- the browser extension, native host or pipe accepting messages they should refuse;
- the MCP server or any part of truestep-record acting on (not only observing) other applications.

## Reporting a vulnerability

Please **do not open a public issue**. Report it privately through GitHub's private vulnerability reporting:
go to the repository's **Security** tab and choose **Report a vulnerability**
(<https://github.com/truestep-dev/truestep-record/security/advisories/new>).

Include what you observed, the steps or a recording that shows it (remove anything personal first), the truestep-record
version or commit, and the Windows and browser versions. We will acknowledge the report, keep you informed and credit
you in the advisory unless you prefer otherwise.

## Supported versions

truestep-record is pre-alpha. Fixes go into the latest commit on `main` and the next release; older releases are not patched.
