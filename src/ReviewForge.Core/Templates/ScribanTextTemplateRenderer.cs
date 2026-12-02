using System.Collections.Concurrent;
using System.Reflection;
using Scriban;
using Scriban.Runtime;

namespace ReviewForge.Core.Templates;

/// <summary>Parses embedded templates once and renders with isolated per-call contexts.</summary>
public sealed class ScribanTextTemplateRenderer : ITextTemplateRenderer
{
    public static ITextTemplateRenderer Default { get; } = new ScribanTextTemplateRenderer();

    private readonly Func<string, string> _Load;
    private readonly ConcurrentDictionary<string, Lazy<Template>> _Templates = new(StringComparer.Ordinal);

    public ScribanTextTemplateRenderer() : this(ReadEmbedded) { }

    internal ScribanTextTemplateRenderer(Func<string, string> load) => _Load = load;

    public string Render(string name, object? model = null)
    {
        var entry = _Templates.GetOrAdd(name, key => new Lazy<Template>(() =>
        {
            var template = Template.Parse(_Load(key), key);
            if (template.HasErrors)
                throw new InvalidOperationException($"Invalid text template '{key}': {string.Join("; ", template.Messages)}");
            return template;
        }, LazyThreadSafetyMode.ExecutionAndPublication));
        Template parsed;
        try { parsed = entry.Value; }
        catch
        {
            _Templates.TryRemove(new KeyValuePair<string, Lazy<Template>>(name, entry));
            throw;
        }

        var context = new TemplateContext
        {
            StrictVariables = true,
            EnableRelaxedMemberAccess = false,
            EnableRelaxedIndexerAccess = false,
            AutoIndent = false,
            // Trusted templates: caller budgets own truncation, never Scriban's default output/loop caps.
            LoopLimit = 0,
            LimitToString = 0,
            MemberFilter = member => member is PropertyInfo,
        };
        var globals = new ScriptObject();
        if (model is not null) globals.Import(model, filter: context.MemberFilter);
        context.PushGlobal(globals);
        return parsed.Render(context);
    }

    private static string ReadEmbedded(string name)
    {
        var resource = "ReviewForge.Core.Templates." + name.Replace('/', '.') + ".scriban";
        using var stream = typeof(ScribanTextTemplateRenderer).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Embedded text template '{name}' is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
