namespace ReviewForge.Core.Templates;

/// <summary>Renders a named embedded text template with explicit presentation data.
/// Missing templates, invalid syntax and missing model members fail visibly.
/// Values are inserted literally, never evaluated as templates; callers own sanitization.</summary>
public interface ITextTemplateRenderer
{
    string Render(string name, object? model = null);
}
