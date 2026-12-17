using Microsoft.Extensions.AI;
using ReviewForge.Core.Editing;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.Reasoning;

/// <summary>Pass-local tool bindings and instructions; the fix result retains this exact editor.</summary>
internal sealed record NativeAgentToolSet(string Instructions, IList<AITool> Tools, HashLineEditor? Editor)
{
    public static NativeAgentToolSet Create(AgentRunRequest request, AgentOptions options,
        ExternalRepositoryTools? externalRepositories = null)
    {
        HashLineEditor? editor = null;
        var tools = new List<AITool>();
        var instructions = request.Profile switch
        {
            ToolProfile.Review => SystemPromptComposer.Compose(options.PromptOverridePath, request.RuleBook),
            ToolProfile.Triage => SystemPromptComposer.ComposeTriage(),
            ToolProfile.Fix => SystemPromptComposer.ComposeFixPass(),
            ToolProfile.Verification => FindingsVerifierPrompt.System,
            _ => throw new ArgumentOutOfRangeException(nameof(request.Profile)),
        };

        if (externalRepositories is not null)
        {
            instructions += "\n" + ScribanTextTemplateRenderer.Default.Render("Prompts/external-repositories-instructions");
            tools.Add(AIFunctionFactory.Create(externalRepositories.List, "external_repo_list"));
            tools.Add(AIFunctionFactory.Create(externalRepositories.ReadFile, "external_repo_read_file"));
            tools.Add(AIFunctionFactory.Create(externalRepositories.Grep, "external_repo_grep"));
        }

        if (request.Profile == ToolProfile.Fix)
        {
            editor = new HashLineEditor(new RepoPathGuard(request.RepoDir), request.WritablePaths!);
            tools.Add(AIFunctionFactory.Create(editor.ReadFileWithHashes));
            tools.Add(AIFunctionFactory.Create(editor.EditFile));
            var fixTools = new ReviewTools(request.Collector, request.ContextStore);
            tools.Add(AIFunctionFactory.Create(fixTools.TaskDone));
        }
        else
        {
            var repoTools = new RepoReadTools(
                request.RepoDir, options.DenyPatterns, options.ReadMaxLines, options.GrepExcludeDirs,
                grepMaxMs: options.GrepMaxMs, grepMaxLines: options.GrepMaxLines,
                diffText: request.DiffText, changedFiles: request.ChangedFiles, diff: request.Diff);
            tools.Add(AIFunctionFactory.Create(repoTools.ReadFile));
            tools.Add(AIFunctionFactory.Create(repoTools.List));
            tools.Add(AIFunctionFactory.Create(repoTools.Grep));
            tools.Add(AIFunctionFactory.Create(repoTools.FileDiff, "repo_file_diff"));
            tools.Add(AIFunctionFactory.Create(repoTools.FindReferences));
            var reviewTools = new ReviewTools(request.Collector, request.ContextStore,
                request.Profile == ToolProfile.Review ? request.RuleBook : null,
                request.ChangedFiles, request.Diff, resolvedKeys: request.ResolvedKeys);
            tools.Add(AIFunctionFactory.Create(reviewTools.ReadContext));
            if (request.Profile == ToolProfile.Review)
            {
                tools.Add(AIFunctionFactory.Create(reviewTools.GetRulebook));
                tools.Add(AIFunctionFactory.Create(reviewTools.RecordFinding));
                tools.Add(AIFunctionFactory.Create(reviewTools.RecordUncertainty));
                tools.Add(AIFunctionFactory.Create(reviewTools.TaskDone));
            }
            else if (request.Profile == ToolProfile.Triage)
            {
                var triageTools = new TriageTools(request.Collector, request.AllowedThreadIds!);
                tools.Add(AIFunctionFactory.Create(triageTools.RecordVerdict));
                tools.Add(AIFunctionFactory.Create(triageTools.TaskDone));
            }
        }

        return new NativeAgentToolSet(instructions, tools, editor);
    }
}
