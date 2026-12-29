# Strata Windows updates

This repository distributes compiled Windows builds. The Unreal project, game code, development assets and player data stay private.

## Game downloads

[Stable releases](https://github.com/jlc12three-ship-it/Strata-updates/releases/latest) become available after the first approved game build. Until then the stable endpoint returns 404. Existing installations can keep their local build. Tools prereleases do not contain Strata and are excluded from the stable channel.

The [Windows channel workflow](https://github.com/jlc12three-ship-it/Strata-updates/actions/workflows/game.yml) checks package integrity and anonymous discovery. A successful workflow test does not establish that a particular installation can run Unreal or apply an update.

## Release engineering

A trusted build machine prepares an isolated project copy, runs the editor target, imports assets with commandlet rendering enabled and cooks a Shipping build. The Windows preparation tool accepts `--prepare-candidate` for unattended builds. It never uploads local files. Preparation and publication are separate operations.

Only the compiled `Strata-Windows-x64.zip` goes into a game release draft. Version tags have the form `vX.Y.Z`. When a build passes actual Windows play testing and update compatibility checks, a trusted publisher can send the `strata-tested-windows` repository event with the tag and approved SHA-256 digest in the `tag` and `sha256` fields. The workflow also accepts the same inputs from an authorised maintainer on main. The publishing job reads the draft without launching its contents. It rejects a changed digest, malformed executable, unsafe file, incomplete cooked data, duplicate version or downgrade.

The job retrieves the pinned and independently verified Windows installer from the launcher candidate, generates `latest.json` and `SHA256SUMS.txt` in the draft, attaches `Strata-Setup.exe`, compares all uploaded asset digests, then publishes the release. A separate Windows job verifies the public manifest, size and SHA-256 and inspects the downloaded package. Existing releases remain available. Game checks use the release marked latest, never the first entry in a list that can contain utilities.

The manifest format is `strata.windows.1`. It records the numeric version, package filename, byte count, SHA-256 and fixed GitHub download URL. The first game release still needs verification against the installed launcher. SHA-256 is an integrity check. The release tools are unsigned development utilities.

## Compiled launcher candidate

The separate `launcher-tools-v1.0.0` prerelease contains the Windows Setup.exe and its test report. It uses the same stable game feed, does not modify the development installation, and keeps installed runtimes in `%LOCALAPPDATA%\\Oddworks\\Strata-Windows`. It verifies every downloaded runtime file, activates a new version after a successful Windows startup check, preserves the preceding version, and supports repair, rollback and offline play. The current version is a candidate until a real packaged Strata game is tested. The legacy launcher is not replaced automatically. Actual Unreal save location, prerequisites, gameplay and migration must be validated with a real game. The launcher and Setup.exe are unsigned. Game updates use a verified complete package and automatic launcher binary updates are not implemented yet.
