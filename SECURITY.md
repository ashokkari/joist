# Security policy

## Supported versions

Security fixes are released for the latest version of every Joist package. All packages share one version number, so updating to the latest release of each package you use is enough.

## Reporting a vulnerability

Please don't open a public issue for a security problem. Report it privately through GitHub: on this repository's **Security** tab, choose **Report a vulnerability**.

Include the affected package and version, what an attacker could do, and steps or code that reproduce it. Once a fix is released, the advisory is published with credit to you, unless you prefer otherwise.

## Dependencies

Joist packages depend only on .NET, ASP.NET Core and Microsoft.Extensions.AI. When one of those has a vulnerability, Joist raises its minimum version in the next release, as 0.2.0 did for System.Text.Json.
