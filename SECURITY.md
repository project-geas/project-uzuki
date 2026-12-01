<!-- SPDX-License-Identifier: AGPL-3.0-only -->
# Security Policy

## Scope

Project Uzuki parses untrusted local disc images (`.iso`) and save files (`save*.json`) and executes translated scene scripts locally. Security-relevant areas include:

- ISO 9660 / dual-layer disc reading and archive extraction (`gameplay/installation/`)
- SHA-256 digest verification against `retail_digests.json`
- Path traversal protection during installation and save/load
- Export package integrity (`--verify-package`) and vendored `wol-engine` SHA-256 verification (`addons/wol_engine/VENDOR.json`)

## Reporting a Vulnerability

Please report security issues privately via GitHub Security Advisories on `project-geas/project-uzuki` rather than opening a public issue. Include reproduction steps, affected version/commit, and impact.
