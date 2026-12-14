# Vault links

Checks the links of an Obsidian vault, and moves or renames notes and folders in it without breaking any link.

It exists because a move outside Obsidian updates no links, and a move inside Obsidian knows nothing about the aliases
of a Hugo site or about anything outside the vault.

## Running it

The vault is the current folder, or the folder given with `--vault <path>` before the command.

- From source, with the .NET 10 SDK: `dotnet run --file vault-links.cs -- [--vault <path>] <command>`.
- From a release, with the .NET 10 runtime: download `vault-links.zip` from the latest release of this repository
  (https://github.com/mikenakis/digital-garden-tooling/releases/latest/download/vault-links.zip), unzip it, and run
  `dotnet vault-links.dll [--vault <path>] <command>`. The workflow `.github/workflows/vault-links.yml` publishes a new
  release on every push that changes this folder.

## Commands

- `check` lists every link whose target does not exist.
- `links <note>` lists the links of one note and what each resolves to.
- `move <old path> <new path> [<old path> <new path> ...] [--dry-run]` moves files or folders (paths absolute, or
  relative to the vault), all at once, with `git mv` when git tracks them.
- `garden-folders [--dry-run]` arranges the folder `Garden` of the vault in folders that follow the `parent` fields of
  its items (see below).

`move` rewrites every link to the moved files and every link inside them: Markdown links, links in HTML `src`/`href`
attributes, reference definitions and wiki links, but not text in code. It keeps the form of each link where it can:
`%20` or raw spaces, an omitted `.md`, and `../../2025/x` paths. When the folder name of a page bundle of a Hugo site
changes, it adds the old address to `aliases` in the front matter of the bundle, so that the old address keeps working.

After the move it resolves every link of the vault again and compares each with its target before the move. If any
link now reaches a different file, or a broken link starts resolving, it undoes the move and every rewrite, and fails.
Finally it lists the places that it does not change and that still mention the old name: plain text in notes, and the
files under the folders that the settings of the user name.

`garden-folders` gives every area and project a folder of its own, named after it and holding its file: the folder it
is in, when that folder already has its name, or else a new folder of that name where its file is. Every task goes into
the `Tasks` folder in the folder of its parent, or into `Tasks/Completed` when it has a `completed` date. Notes, and
tasks whose parent is no area or project, stay where they are. Items already in place are left alone, and the moves
are made like `move`, with every link rewritten and verified.

## Settings

The settings of a vault are in `.vault-links.json` at the root of the vault, so that they travel with it. They name the
Hugo sites in the vault, each with its content folder (relative to the vault) and the permalink of each section, in
which `:contentbasename` stands for the folder name of the bundle:

```json
{
	"hugoSites": [
		{
			"content": "blog.example.com/content",
			"permalinks": { "post": "/post/:contentbasename/", "page": "/:contentbasename/" }
		}
	]
}
```

The settings of a user are in `.vault-links.json` in the home folder, because they name folders of the machine. They
name the folders to search for mentions of a moved note (relative to the home folder, or absolute), and the names of
folders to skip in that search:

```json
{
	"mentionFolders": [ "Documents/repositories", ".claude" ],
	"skippedFolderNames": [ "temp", "plugins" ]
}
```

Both files are optional, and both accept comments.
