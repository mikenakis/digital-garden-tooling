# Obsidian

- The vault is claude-first (see `README.md`): commit and push your changes as you see fit, blog posts and task board included, and never ask me about committing or pushing.
- When a task is done and verified, offer to move its card to Done on the task board.
- Blog publishing (`blog.michael.gr\_hugo-publish.bat`): when publishing comes up, don't ask me to publish; offer to do it yourself, and do it once I say yes. Always commit before publishing: posts get their "last updated" timestamps from git, so uncommitted changes publish with wrong ones.
- When I approve publishing, that approval covers committing and pushing whatever is uncommitted in this vault (including the task board files under `_Kanban`) and publishing, without asking again.
- Moving a `#blog` card to Done includes publishing the blog.
- Never publish the blog without my prior permission. Approving an edit is not that permission; it comes either from me explicitly or from a rule I invoke (e.g. moving a `#blog` card to Done). Drafts are never published: a draft is anything under `blog.michael.gr\drafts`, and any post marked `draft: true` in its front matter, even under `blog.michael.gr\content`.
- Every change in `..\blog.michael.gr-hugo-theme-customizations` (an override of a theme file) must carry a comment starting with `michael.gr:` that says what was changed and why, in that file's comment syntax (e.g. `{{/* michael.gr: ... */}}` in templates, `/* michael.gr: ... */` in SCSS).
- When a task needs a change to a theme file (in `..\hugo-themes\hugo-theme-stack`) that has no copy in `..\blog.michael.gr-hugo-theme-customizations` yet, first copy the theme file into `..\blog.michael.gr-hugo-theme-customizations` unchanged and commit just that, without asking (e.g. "CL-12: Copy tile.html from the theme unchanged"); then make the changes and leave them uncommitted for my review, so that the diff shows only what was changed.
