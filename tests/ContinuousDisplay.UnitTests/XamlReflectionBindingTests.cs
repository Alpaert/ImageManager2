using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ImageManager.App;
using ImageManager.Core.Models;
using Xunit;

namespace ContinuousDisplay.UnitTests;

/// <summary>
/// 静态校验 src/ImageManager.App 下所有 .axaml 中的 {ReflectionBinding ...} 路径：
/// 由于 Avalonia 编译器不会对 ReflectionBinding 做强类型检查，本测试解析最近祖先的 x:DataType
/// 并通过反射验证每一级属性都真实存在且可读，防止重命名/删除 ViewModel 属性后静默绑定失效。
/// </summary>
public sealed class XamlReflectionBindingTests
{
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly Assembly[] CandidateAssemblies =
    [
        typeof(App).Assembly,
        typeof(ImageMeta).Assembly
    ];

    private static readonly Regex ReflectionBindingRegex = new(
        @"\{ReflectionBinding\s+(?<body>[^{}]*(?:\{[^{}]*\}[^{}]*)*)\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    [Fact]
    public void AllReflectionBindingsInAppXaml_ResolveToExistingPublicProperties()
    {
        var appDir = FindAppSourceDirectory();
        var checkedCount = 0;
        var failures = new List<string>();

        foreach (var file in Directory.EnumerateFiles(appDir, "*.axaml", SearchOption.AllDirectories))
        {
            var normalized = file.Replace('\\', '/');
            if (normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase))
                continue;

            var relative = Path.GetRelativePath(appDir, file).Replace('\\', '/');
            var doc = XDocument.Load(file, LoadOptions.SetLineInfo);

            foreach (var element in doc.Descendants())
            {
                foreach (var attr in element.Attributes())
                {
                    if (!attr.Value.Contains("{ReflectionBinding", StringComparison.Ordinal))
                        continue;

                    foreach (Match match in ReflectionBindingRegex.Matches(attr.Value))
                    {
                        var body = match.Groups["body"].Value.Trim();
                        var lineInfo = (System.Xml.IXmlLineInfo)attr;
                        var location = lineInfo.HasLineInfo() ? $"{relative}:{lineInfo.LineNumber}" : relative;

                        var path = ExtractBindingPath(body);
                        if (string.IsNullOrEmpty(path) || path == ".")
                            continue;

                        // Skip element-name (#foo.Bar) or $self / $parent bindings that don't target x:DataType directly.
                        if (path.StartsWith('#') || path.StartsWith("$self", StringComparison.Ordinal) ||
                            path.StartsWith("$parent", StringComparison.Ordinal))
                            continue;

                        var rootType = ResolveEffectiveDataContextType(element, attr, out var typeError);
                        if (rootType is null)
                        {
                            failures.Add($"  {location} ({attr.Name.LocalName}): {typeError}");
                            continue;
                        }

                        checkedCount++;
                        if (!TryResolvePropertyPath(rootType, path, out var missingSegment, out var onType))
                        {
                            failures.Add($"  {location} ({attr.Name.LocalName}): ReflectionBinding '{path}' 在类型 {onType.FullName} 上找不到公共属性 '{missingSegment}'");
                        }
                    }
                }
            }
        }

        Assert.True(checkedCount > 0, "Expected at least one ReflectionBinding to be verified in src/ImageManager.App.");
        Assert.True(
            failures.Count == 0,
            "检测到失效的 XAML ReflectionBinding 路径：" + Environment.NewLine + string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public void PropertyPathResolver_DetectsMissingNestedProperty()
    {
        var ok = TryResolvePropertyPath(typeof(ImageManager.App.Models.FolderViewItem), "DisplayName", out _, out _);
        Assert.True(ok);

        var bad = TryResolvePropertyPath(typeof(ImageManager.App.Models.FolderViewItem), "NonExistentProperty", out var seg, out _);
        Assert.False(bad);
        Assert.Equal("NonExistentProperty", seg);
    }

    private static string? ExtractBindingPath(string body)
    {
        // Split top-level comma-separated markup extension arguments (ignoring nested {...}).
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < body.Length; i++)
        {
            switch (body[i])
            {
                case '{': depth++; break;
                case '}': depth--; break;
                case ',' when depth == 0:
                    parts.Add(body[start..i].Trim());
                    start = i + 1;
                    break;
            }
        }
        parts.Add(body[start..].Trim());

        // Check if RelativeSource / ElementName / Source overrides DataContext.
        foreach (var part in parts)
        {
            if (part.StartsWith("ElementName=", StringComparison.Ordinal) ||
                part.StartsWith("RelativeSource=", StringComparison.Ordinal) ||
                part.StartsWith("Source=", StringComparison.Ordinal))
                return null;
        }

        foreach (var part in parts)
        {
            if (part.StartsWith("Path=", StringComparison.Ordinal))
                return part["Path=".Length..].Trim().Trim('\'', '"');
        }

        var first = parts.FirstOrDefault();
        if (string.IsNullOrEmpty(first) || first.Contains('='))
            return null;
        return first.Trim().Trim('\'', '"');
    }

    private static readonly Regex AnyBindingRegex = new(
        @"\{(?:Reflection)?Binding\s+(?<body>[^{}]*(?:\{[^{}]*\}[^{}]*)*)\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static Type? ResolveEffectiveDataContextType(XElement element, XAttribute targetAttr, out string error)
    {
        var chain = new List<XElement>();
        XElement? dataTypeOwner = null;
        string? dataTypeName = null;
        for (var cur = element; cur is not null; cur = cur.Parent)
        {
            chain.Add(cur);
            var dt = cur.Attribute(XamlNs + "DataType")?.Value;
            if (!string.IsNullOrWhiteSpace(dt))
            {
                dataTypeOwner = cur;
                dataTypeName = dt.Trim();
                break;
            }
        }

        if (dataTypeOwner is null || dataTypeName is null)
        {
            error = "无法找到对应的祖先 x:DataType";
            return null;
        }

        var currentType = ResolveClrType(dataTypeName, dataTypeOwner);
        if (currentType is null)
        {
            error = $"无法解析 x:DataType='{dataTypeName}'";
            return null;
        }

        // Walk down from dataTypeOwner to element, applying any DataContext="{Binding ...}" scope shifts.
        chain.Reverse();
        foreach (var node in chain)
        {
            var dcAttr = node.Attribute("DataContext");
            if (dcAttr is null || ReferenceEquals(dcAttr, targetAttr))
                continue;

            var m = AnyBindingRegex.Match(dcAttr.Value);
            if (!m.Success)
                continue;

            var dcPath = ExtractBindingPath(m.Groups["body"].Value.Trim());
            if (string.IsNullOrEmpty(dcPath) || dcPath == "." ||
                dcPath.StartsWith('#') || dcPath.StartsWith("$", StringComparison.Ordinal))
                continue;

            if (!TryResolvePropertyPath(currentType, dcPath, out var missing, out var onType, out var resolvedType))
            {
                error = $"祖先/自身 DataContext 路径 '{dcPath}' 在类型 {onType.FullName} 上找不到属性 '{missing}'";
                return null;
            }
            currentType = resolvedType;
        }

        error = string.Empty;
        return currentType;
    }

    private static Type? ResolveClrType(string xamlTypeName, XElement contextElement)
    {
        var colon = xamlTypeName.IndexOf(':');
        if (colon <= 0)
            return null;

        var prefix = xamlTypeName[..colon];
        var typeName = xamlTypeName[(colon + 1)..];
        var xmlNs = contextElement.GetNamespaceOfPrefix(prefix)?.NamespaceName;
        if (string.IsNullOrWhiteSpace(xmlNs))
            return null;

        string? clrNamespace = null;
        if (xmlNs.StartsWith("using:", StringComparison.Ordinal))
        {
            clrNamespace = xmlNs["using:".Length..];
        }
        else if (xmlNs.StartsWith("clr-namespace:", StringComparison.Ordinal))
        {
            var rest = xmlNs["clr-namespace:".Length..];
            var semi = rest.IndexOf(';');
            clrNamespace = semi >= 0 ? rest[..semi] : rest;
        }

        if (string.IsNullOrWhiteSpace(clrNamespace))
            return null;

        var fullName = $"{clrNamespace}.{typeName}";
        foreach (var asm in CandidateAssemblies)
        {
            var t = asm.GetType(fullName, throwOnError: false, ignoreCase: false);
            if (t is not null)
                return t;
        }
        return null;
    }

    private static bool TryResolvePropertyPath(Type rootType, string path, out string missingSegment, out Type failingType) =>
        TryResolvePropertyPath(rootType, path, out missingSegment, out failingType, out _);

    private static bool TryResolvePropertyPath(Type rootType, string path, out string missingSegment, out Type failingType, out Type resolvedType)
    {
        var current = rootType;
        var cleanPath = path.TrimStart('!');
        foreach (var rawSegment in cleanPath.Split('.'))
        {
            var segment = rawSegment.Trim();
            var bracket = segment.IndexOf('[');
            if (bracket >= 0)
                segment = segment[..bracket];
            if (string.IsNullOrEmpty(segment))
                continue;

            var prop = current.GetProperty(segment, BindingFlags.Public | BindingFlags.Instance);
            if (prop is null || !prop.CanRead)
            {
                missingSegment = segment;
                failingType = current;
                resolvedType = current;
                return false;
            }
            current = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
        }

        missingSegment = string.Empty;
        failingType = current;
        resolvedType = current;
        return true;
    }

    private static string FindAppSourceDirectory()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            var candidate = Path.Combine(current.FullName, "src", "ImageManager.App");
            if (Directory.Exists(candidate))
                return candidate;
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate src/ImageManager.App from test output directory.");
    }
}
