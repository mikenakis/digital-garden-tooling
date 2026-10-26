# Obsidian

- When a task is done and verified, offer, as a single question, to move the task to Done on the task board, and commit. (Not push).
- Blog publishing (`blog.michael.gr\_hugo-publish.bat`): when publishing comes up, don't ask me to publish; offer to do it yourself, and do it once I say yes. Always commit before publishing: posts get their "last updated" timestamps from git, so uncommitted changes publish with wrong ones.
- When I approve pushing and publishing, that approval covers committing whatever is uncommitted in this vault (including the task board files under `_Kanban`), pushing, and publishing, without asking again.
- Moving a `#blog` card to Done includes committing and pushing everything (unlike other cards) and publishing the blog.
- Never commit, push or publish blog changes without my prior permission. Approving an edit is not that permission; it comes either from me explicitly or from a rule I invoke (e.g. moving a `#blog` card to Done, which includes committing, pushing and publishing).
- Every change in `..\blog.michael.gr-hugo-theme-customizations` (an override of a theme file) must carry a comment starting with `michael.gr:` that says what was changed and why, in that file's comment syntax (e.g. `{{/* michael.gr: ... */}}` in templates, `/* michael.gr: ... */` in SCSS).
- When a task needs a change to a theme file (in `..\hugo-themes\hugo-theme-stack`) that has no copy in `..\blog.michael.gr-hugo-theme-customizations` yet, first copy the theme file into `..\blog.michael.gr-hugo-theme-customizations` unchanged and commit just that, without asking (e.g. "CL-12: Copy tile.html from the theme unchanged"); then make the changes and leave them uncommitted for my review, so that the diff shows only what was changed.
