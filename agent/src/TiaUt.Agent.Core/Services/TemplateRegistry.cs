using TiaUt.Agent.Core.Abstractions;

namespace TiaUt.Agent.Core.Services;

/// <summary>
/// Discovers whitelisted TIA Portal template projects (*.ap17..*.ap21) inside --template-dir.
/// Prevents remote clients from referencing arbitrary Windows filesystem paths.
/// </summary>
public sealed class TemplateRegistry
{
    private static readonly string[] SupportedExtensions = [".ap21", ".ap20", ".ap19", ".ap18", ".ap17"];
    private readonly string? _templateDir;

    public TemplateRegistry(string? templateDir)
    {
        _templateDir = string.IsNullOrWhiteSpace(templateDir) ? null : Path.GetFullPath(templateDir);
    }

    public IReadOnlyList<TemplateDescriptor> ListTemplates()
    {
        if (string.IsNullOrWhiteSpace(_templateDir) || !Directory.Exists(_templateDir))
        {
            return Array.Empty<TemplateDescriptor>();
        }

        var found = new List<TemplateDescriptor>();
        foreach (var file in Directory.GetFiles(_templateDir, "*.ap*", SearchOption.AllDirectories))
        {
            var ext = Path.GetExtension(file).ToLowerInvariant();
            if (!SupportedExtensions.Contains(ext))
            {
                continue;
            }

            var projectDir = Path.GetDirectoryName(file)!;
            var id = Path.GetFileName(projectDir);
            if (string.Equals(projectDir, _templateDir, StringComparison.OrdinalIgnoreCase))
            {
                id = Path.GetFileNameWithoutExtension(file);
            }

            var version = "V" + ext[3..]; // .ap21 -> V21
            found.Add(new TemplateDescriptor(id, file, version));
        }

        return found
            .GroupBy(t => t.TemplateId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(t => t.TemplateId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public TemplateDescriptor Resolve(string templateId)
    {
        if (string.IsNullOrWhiteSpace(templateId))
        {
            throw new ArgumentException("template_id must be specified.");
        }

        if (templateId.Contains("..") || templateId.Contains('/') || templateId.Contains('\\'))
        {
            throw new ArgumentException($"Invalid template_id '{templateId}'.");
        }

        var all = ListTemplates();
        var match = all.FirstOrDefault(t => string.Equals(t.TemplateId, templateId.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            var available = all.Count == 0 ? "(none found in --template-dir)" : string.Join(", ", all.Select(t => t.TemplateId));
            throw new FileNotFoundException($"Template '{templateId}' not found. Available templates: {available}");
        }
        return match;
    }
}
