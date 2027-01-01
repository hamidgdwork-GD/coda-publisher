# Coda Publisher

Updates the game's **Sdks** page on Coda with the SDK versions found in this project,
the project version, bundle code and update date,
and its **AppLovin Adapters** table (Android and iOS versions, current and latest) like MAX's Integration Manager.

1. In Unity, open **Window > Package Manager > + > Add package from git URL** and paste this repository's link ending in `.git`.
2. Open **Tools > Coda Publisher**.
3. First time on a computer: paste the link of the team's Coda doc and the shared Coda token. Ask your team lead for both.
4. First time in a project: choose the game.
5. After a build: check the versions and click **Publish to Coda**.

## Update

Open **Window > Package Manager**, choose **Coda Publisher** and click **Update**.

## Release a new version (maintainers)

1. Change the code, then raise `version` in `package.json` and add a line to `CHANGELOG.md`.
2. Commit and push to `main`. Every new file needs its `.meta` file, or Unity ignores it.

## Good to know

The token and the doc are saved on the computer (Unity EditorPrefs), not in the project. Never commit the token or the doc link.
The chosen game is saved in `ProjectSettings/CodaPublisher.json`; commit that file.

The tool can only write to a page called "Sdks" inside LiveOps: it sets version cells and adds missing rows in the
SDK and adapters tables, adds the adapters table once at the end of the page, and keeps one "Last Updated" heading at the top. It cannot delete or edit anything
else (see `CheckWrite` in `Editor/CodaClient.cs`).

To support another SDK, add a `Rule` in `Editor/SdkDetector.cs`.
