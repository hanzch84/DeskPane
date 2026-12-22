# Security & Code Signing Policy

## Supported Versions

Only the latest release on the `main` branch is actively supported with security and bug fixes.

## Reporting a Vulnerability

If you discover a security vulnerability in DeskPane, please report it responsibly via [GitHub Security Advisories](https://github.com/hanzch84/DeskPane/security/advisories/new) or open a private report instead of posting exploit details publicly.

## Code Signing Policy

* All official release binaries are built exclusively in automated, public [GitHub Actions](https://github.com/hanzch84/DeskPane/actions) workflows directly from tagged commits on this repository.
* No locally built or unsigned ad-hoc binaries are submitted for code signing.
* Code signing approval is restricted to repository maintainers (`hanzch84`).
* SHA-256 checksums (`SHA256SUMS.txt`) are published alongside every release artifact.

## Privacy & Telemetry

DeskPane operates **100% locally** on your Windows device. It contains **no advertisements, no telemetry, no analytics, and makes no outbound network connections**. See [PRIVACY.md](PRIVACY.md) for details.
