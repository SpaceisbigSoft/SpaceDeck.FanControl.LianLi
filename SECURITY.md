# Security Policy

This is a small, single-maintainer project. The plugin talks to USB HID fan controllers; it does not use the network and has no server-side component.

## Reporting a Vulnerability

Please report security issues privately through GitHub's [private vulnerability reporting](https://github.com/lewisgibson/FanControl.LianLi/security/advisories/new) (the "Report a vulnerability" button on the Security tab) instead of opening a public issue. Reports are handled as time allows. Please do not disclose the issue publicly until a fix is available.

## Supported Versions

Only the latest release is supported. Older releases do not receive fixes.

## SpaceDeck's build

This repository is also SpaceDeck's fork, and the build SpaceDeck ships (`FanControl.LianLi-SpaceDeck.dll`, see [SPACEDECK.md](SPACEDECK.md)) does more than the plugin above. FanControl may run it as LocalSystem inside its service, so it treats everything below as reachable by any program on the PC:

- **An OpenRGB SDK server on `127.0.0.1:6743`**, the loopback address only, for the GALAHAD II Vision LCD's screen ring. Any local program can connect: at most four clients, every packet size-checked and decoded exactly, and no client byte ever reaches the cooler as a command.
- **Two named-pipe clients to SpaceDeck's collector service**: `\\.\pipe\SpaceDeck.Plugins` (write-only, the readings) and `\\.\pipe\SpaceDeck.Screen` (read-only, JPEG frames for the cooler's screen). Both connect at the identification level and talk only to a server that is the `SpaceDeckCollector` service's own process.

Please report issues in SpaceDeck's build, or anything above, privately to SpaceDeck at <https://github.com/SpaceisbigSoft/SpaceDeck/security/advisories/new> rather than to the upstream project. Only SpaceDeck's latest build is supported.
