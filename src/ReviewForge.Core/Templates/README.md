# Runtime text templates

Edit agent prompts in `Prompts/` and published PR wording in `Comments/`.
Files are embedded at build time; there is no runtime template directory or hot reload.

## Names and rendering

- `*-system`: agent system instructions.
- `*-user`: user-message layout.
- `verify-findings-instructions`: verifier identity text, intentionally sent in the user role.
- Other names identify a comment, summary or reusable section, not its calling stage.

`ITextTemplateRenderer.Render("Prompts/review-user", model)` uses names relative to this
folder, without `.scriban`. `ScribanTextTemplateRenderer.Default` is the shared renderer;
builders and formatters can accept another implementation. Parsed templates are cached;
render contexts and model values are not shared across calls. Missing variables, members,
resources and invalid template syntax throw rather than silently dropping instructions.

Model property names use Scriban's `snake_case` convention. Keep models limited to
presentation values. Values containing `{{ ... }}` remain literal data and are not
rendered again. Automatic indentation is disabled to preserve code and suggestion bytes.

## Safety and compatibility

Keep trust-boundary sanitization, XML escaping, diff truncation, writable-set selection,
suggestion fences, verifier submission identity and final prompt-size checks in C#.
Templates own wording, headings and conditional presentation, not authorization or tools.
Do not add dynamic evaluation or filesystem includes.

Comments use LF line endings. Prompt templates use explicit `nl` values where the prior
builder used platform newlines; `-}}` consumes source whitespace after those values.
Do not trim an entire prompt or comment unless its caller already did so.

The bot preamble and committed-fix sentence also support bot identification and retry
reconciliation. Preserve the committed-fix sentence byte-for-byte when changing layouts.
Preamble changes require backward-compatible recognition in `AdoCommentBotClassifier`;
it recognizes both the compact preamble and the original quoted-content warning.

`Review:PromptOverridePath` still loads literal Markdown, never Scriban source. Fix and
resolve-triage system prompts remain embedded-only in runtime wiring. Tool descriptions,
tool responses, rule-pack JSON and conventional-commit protocols are outside this folder.
