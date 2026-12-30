# Security Policy

Network Optimizer holds credentials for your UniFi Console, your Gateway, and your Devices, so security reports go to the front of the line.

## Reporting a vulnerability

Report it privately through GitHub: [open a private vulnerability report](https://github.com/Ozark-Connect/NetworkOptimizer/security/advisories/new). Only you and the maintainer can see it, and we can work through the details there.

Or email it to tj@ozarkconnect.net. Either one works.

Never report a security issue in a public issue, a pull request, or on Discord.

## What to include

- Your Network Optimizer version (shown in the footer at the bottom of every page) and how you run it (Docker, Windows, macOS, Proxmox)
- The part it affects: the web app, the On-Site Agent, the AP Agent, or an install script
- What an attacker needs to start with (network access, a signed-in account and its role) and what they gain
- Steps to reproduce it, with any logs or requests that show it, or the code path if you found it by reading the code

Sanitize credentials, API keys, and public IP addresses before attaching anything. You don't need to include a patch, and a finding from code analysis alone is fine: every report is worth investigating.

## Supported versions

Security fixes ship in a new release, not as backports to older versions. Check that the problem still exists on the [latest release](https://github.com/Ozark-Connect/NetworkOptimizer/releases/latest) before you report it, and stay on the latest release to get the fixes.

## What happens next

Patch releases ship often, so a valid security concern is typically fixed in a release within a few days. Please keep the details private until that release is out.

Reports get credited in the release notes. If you'd rather stay anonymous, say so in the report.

## Everything else

Bugs with no security impact go in [GitHub Issues](https://github.com/Ozark-Connect/NetworkOptimizer/issues), and install or setup questions go to the [Network Optimizer Discord](https://discord.gg/pHrmzbBCY3). See [CONTRIBUTING.md](CONTRIBUTING.md) for how both work.
