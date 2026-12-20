# Digital garden tooling

The code that builds and publishes blog.michael.gr (`Scripting`), the tool that checks the links of the vault and
moves notes in it (`vault-links`, see its README), and the instructions of Claude Code for the digital garden
(`CLAUDE.md`, `.claude`).

The digital garden is a plain folder (`Documents\digital-garden` on Mistletoe, `~/projects/digital-garden` on the
Nuc), not a repository, holding:

- `digital-garden-obsidian-vault`: the Obsidian vault, a clone of `mikenakis/digital-garden-obsidian-vault`, with the
  blog (`blog.michael.gr`) and the Garden; the publish workflow (`.github/workflows/publish-blog.yml`) lives there too.
- `digital-garden-tooling`: this repository, `mikenakis/digital-garden-tooling`; Obsidian never sees it.
- `blog.michael.gr-hugo-theme-customizations`: a clone of its own repository, public, so that Michael can show it to
  people (for example, to get help when something is wrong); don't merge it into another repository.
- `hugo-themes`: where Michael clones the Hugo theme Stack (`hugo-themes/hugo-theme-stack`).
- `temp`: created by the build.
- `CLAUDE.md` and `.claude/settings.json`: Michael starts Claude Code in the digital garden folder, which is not a
  repository, so these two are copies: `CLAUDE.md` holds only the line `@digital-garden-tooling/CLAUDE.md`, which
  imports the `CLAUDE.md` of this repository, and `.claude/settings.json` is a copy of the one here.

`Scripting` takes the digital garden folder as `--digital-garden-directory`, and finds everything else in it by the
names above.

History: until 2026-12-03 this was the repository `mikenakis/digital-garden-programming`; from 2026-12-03 to
2026-12-06 it was the folder `tooling` of the repository `mikenakis/digital-garden`, which held the vault in its folder
`obsidian`, and which is now `mikenakis/digital-garden-obsidian-vault`. `CLAUDE.md` and `.claude` come from the same
repository, with their history. From 2026-12-06 to 2026-12-14 the clones were named `tooling` and `obsidian-vault`;
since then each is named after its repository.

Designation: claude-first. (Claude commits and pushes changes here without asking.)
