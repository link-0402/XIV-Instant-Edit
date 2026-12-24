using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Xml;
using System.Xml.Linq;

namespace InstantEdit.Studio.Services.Stash;

/// <summary>Reads the parts of a Collada .dae the stash needs: the diffuse each material samples, and where its meshes lie on the UV map.</summary>
internal static class ColladaFile
{
    /// <summary>How deep a .dae may nest: Collada's libraries need about 10 levels.</summary>
    private const int MaxDepth = 64;
    private const long MaxCharacters = 256L * 1024 * 1024;

    /// <summary>
    /// Each material of the .dae with the image its diffuse samples, as the image names its file: the material's
    /// instance_effect, the effect's diffuse texture, its sampler and surface, the image. Only the image, effect and
    /// material libraries are read (they follow megabytes of geometry). None for a file that can't be read.
    /// </summary>
    public static List<(string Material, string Image)> Diffuses(string dae)
    {
        var libraries = new List<XElement>();
        if (!Walk(dae, reader =>
            {
                if (reader.LocalName is not ("library_images" or "library_effects" or "library_materials"))
                    return false;
                libraries.Add((XElement)XNode.ReadFrom(reader));
                return true;
            }))
            return new();

        var images = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var image in libraries.SelectMany(l => All(l, "image")))
            if (Attribute(image, "id") is { Length: > 0 } id && All(image, "init_from").FirstOrDefault()?.Value.Trim() is { Length: > 0 } file)
                images.TryAdd(id, file);
        var effects = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var effect in libraries.SelectMany(l => All(l, "effect")))
        {
            if (Attribute(effect, "id") is not { Length: > 0 } id
                || All(effect, "diffuse").SelectMany(d => d.Elements()).FirstOrDefault(e => e.Name.LocalName == "texture") is not { } texture
                || Attribute(texture, "texture") is not { Length: > 0 } sampler)
                continue;
            var parameters = new Dictionary<string, XElement>(StringComparer.Ordinal);
            foreach (var parameter in All(effect, "newparam"))
                if (Attribute(parameter, "sid") is { Length: > 0 } sid)
                    parameters.TryAdd(sid, parameter);
            string? Param(string sid, string child) => parameters.GetValueOrDefault(sid) is { } p ? All(p, child).FirstOrDefault()?.Value.Trim() : null;
            // The texture names a sampler, its source a surface, and that the image; some exporters name the image itself.
            var image = Param(sampler, "source") is { } surface ? Param(surface, "init_from") : sampler;
            if (image is { Length: > 0 })
                effects.TryAdd(id, image);
        }
        var found = new List<(string Material, string Image)>();
        foreach (var material in libraries.SelectMany(l => All(l, "material")))
            if (Attribute(material, "id") is { Length: > 0 } id
                && All(material, "instance_effect").FirstOrDefault() is { } instance && Attribute(instance, "url") is { } url
                && effects.TryGetValue(url.TrimStart('#'), out var image) && images.TryGetValue(image, out var file))
                found.Add((id, file));
        return found;
    }

    /// <summary>
    /// The points of the UV map the meshes of each of the .dae's materials use, as <see cref="UvPoint"/> gives them for a game
    /// model's (whose V runs the other way). A mesh names its material by a symbol, which the scene binds to one. Materials without a
    /// diffuse are listed too. Empty for a file that can't be read.
    /// </summary>
    public static Dictionary<string, HashSet<uint>> UvPoints(string dae, CancellationToken cancel = default)
    {
        var bySymbol = new Dictionary<(string Geometry, string Symbol), HashSet<uint>>();
        var bound = new List<(string Geometry, string Symbol, string Material)>();
        var read = Walk(dae, reader =>
        {
            switch (reader.LocalName)
            {
                case "library_geometries":
                    // One mesh at a time: together they are most of the file.
                    foreach (var geometry in Children(reader))
                    {
                        cancel.ThrowIfCancellationRequested();
                        AddPoints(geometry, bySymbol);
                    }
                    return true;
                case "library_visual_scenes" or "library_nodes":
                    foreach (var instance in All((XElement)XNode.ReadFrom(reader), "instance_geometry"))
                        foreach (var material in All(instance, "instance_material"))
                            if (Attribute(instance, "url") is { } url && Attribute(material, "symbol") is { } symbol && Attribute(material, "target") is { } target)
                                bound.Add((url.TrimStart('#'), symbol, target.TrimStart('#')));
                    return true;
                default:
                    return false;
            }
        });
        var result = new Dictionary<string, HashSet<uint>>(StringComparer.OrdinalIgnoreCase);
        if (!read)
            return result;
        var materials = bound.Distinct().ToLookup(b => (b.Geometry, b.Symbol), b => b.Material);
        foreach (var (key, points) in bySymbol)
            foreach (var material in materials[key].DefaultIfEmpty(key.Symbol))
                if (!result.TryAdd(material, points))
                    result[material] = new HashSet<uint>(result[material].Concat(points));
        return result;
    }

    /// <summary>
    /// A UV coordinate as the game's models store it, two half floats in one number, so a point of a model and the point of the
    /// .dae it came from are equal whichever precision the model was saved with; null for one that isn't a number a half float holds.
    /// </summary>
    public static uint? UvPoint(Vector2 uv)
    {
        var (u, v) = ((Half)uv.X, (Half)uv.Y);
        if (!Half.IsFinite(u) || !Half.IsFinite(v))
            return null;
        static uint Bits(Half h) => h == Half.Zero ? 0u : BitConverter.HalfToUInt16Bits(h);   // -0 is 0
        return Bits(u) << 16 | Bits(v);
    }

    private static void AddPoints(XElement geometry, Dictionary<(string Geometry, string Symbol), HashSet<uint>> bySymbol)
    {
        var id = Attribute(geometry, "id") ?? string.Empty;
        var maps = new Dictionary<string, (float[] Values, int Stride)>(StringComparer.Ordinal);
        foreach (var faces in geometry.Descendants().Where(e => e.Name.LocalName is "triangles" or "polylist" or "polygons"))
        {
            var inputs = faces.Elements().Where(e => e.Name.LocalName == "input").ToList();
            int Offset(XElement input) => int.TryParse(Attribute(input, "offset"), NumberStyles.None, CultureInfo.InvariantCulture, out var offset) ? offset : 0;
            // The first UV map, which is the one a game model's textures are on.
            if (Attribute(faces, "material") is not { Length: > 0 } symbol
                || inputs.FirstOrDefault(i => Attribute(i, "semantic") == "TEXCOORD") is not { } uv
                || Attribute(uv, "source")?.TrimStart('#') is not { Length: > 0 } source)
                continue;
            if (!maps.TryGetValue(source, out var map))
                maps[source] = map = Values(geometry, source);
            if (!bySymbol.TryGetValue((id, symbol), out var points))
                bySymbol[(id, symbol)] = points = new HashSet<uint>();
            int stride = inputs.Max(Offset) + 1, at = Offset(uv);
            foreach (var indices in faces.Descendants().Where(e => e.Name.LocalName == "p"))
            {
                int i = 0;
                foreach (var range in indices.Value.AsSpan().SplitAny(Spaces))
                {
                    var word = indices.Value.AsSpan()[range];
                    if (word.IsEmpty || i++ % stride != at)
                        continue;
                    if (int.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && (index + 1L) * map.Stride <= map.Values.Length
                        && UvPoint(new Vector2(map.Values[index * map.Stride], 1f - map.Values[index * map.Stride + 1])) is { } point)
                        points.Add(point);
                }
            }
        }
    }

    /// <summary>The numbers of a mesh's source, and how many belong to one point (a UV map may have a third).</summary>
    private static (float[] Values, int Stride) Values(XElement geometry, string source)
    {
        var element = All(geometry, "source").FirstOrDefault(s => Attribute(s, "id") == source);
        var text = element == null ? string.Empty : All(element, "float_array").FirstOrDefault()?.Value ?? string.Empty;
        var values = new List<float>();
        foreach (var range in text.AsSpan().SplitAny(Spaces))
            if (text.AsSpan()[range] is { IsEmpty: false } word)
                values.Add(float.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : float.NaN);
        var accessor = element == null ? null : All(element, "accessor").FirstOrDefault();
        return (values.ToArray(), int.TryParse(accessor == null ? null : Attribute(accessor, "stride"), NumberStyles.None, CultureInfo.InvariantCulture, out var stride) && stride >= 2 ? stride : 2);
    }

    private const string Spaces = " \t\r\n";

    private static IEnumerable<XElement> All(XContainer container, string name) => container.Descendants().Where(e => e.Name.LocalName == name);

    private static string? Attribute(XElement element, string name) => element.Attribute(name)?.Value.Trim();

    /// <summary>The elements right inside the one the reader is on, read one at a time; the reader ends after it.</summary>
    private static IEnumerable<XElement> Children(XmlReader reader)
    {
        bool empty = reader.IsEmptyElement;
        reader.Read();
        if (empty)
            yield break;
        while (!reader.EOF && reader.NodeType != XmlNodeType.EndElement)
            if (reader.NodeType == XmlNodeType.Element)
                yield return (XElement)XNode.ReadFrom(reader);
            else
                reader.Read();
        reader.Read();
    }

    /// <summary>
    /// Goes through the .dae's libraries: <paramref name="library"/> reads the one the reader is on to its end and says so, or
    /// leaves it to be skipped. False for a file that can't be read, isn't Collada or nests too deep.
    /// </summary>
    private static bool Walk(string dae, Func<XmlReader, bool> library)
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, IgnoreComments = true, IgnoreWhitespace = true, MaxCharactersInDocument = MaxCharacters,
            };
            using var stream = File.OpenRead(dae);
            // A first pass only measures: reading a file nested deeper than Collada ever is would overflow the stack.
            using (var probe = XmlReader.Create(stream, settings))
                while (probe.Read())
                    if (probe.Depth > MaxDepth)
                        return false;
            stream.Position = 0;
            using var reader = XmlReader.Create(stream, settings);
            if (reader.MoveToContent() != XmlNodeType.Element || reader.LocalName != "COLLADA" || reader.IsEmptyElement)
                return false;
            reader.Read();
            while (!reader.EOF && reader.NodeType != XmlNodeType.EndElement)
            {
                if (reader.NodeType != XmlNodeType.Element)
                    reader.Read();
                else if (!library(reader))
                    reader.Skip();
            }
            return true;
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
