using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using PatchSync.CLI.Services;
using PatchSync.CLI.Services.Output;

namespace PatchSync.CLI.Tests.Services;

/// <summary>The <c>--json</c> wire shape frozen for 1.0: camelCase string enums everywhere, readable escaping.</summary>
public sealed class OwnerJsonWireTests
{
    /// <summary>Every enum reachable from a registered envelope, found by walking the source-generated metadata.</summary>
    public static TheoryData<Type> EnvelopeEnums()
    {
        var options = OwnerJsonContext.WireOptions;
        var seen = new HashSet<Type>();
        var enums = new SortedSet<Type>(Comparer<Type>.Create((a, b) => string.CompareOrdinal(a.FullName, b.FullName)));
        var pending = new Stack<Type>(typeof(OwnerJsonContext).GetCustomAttributesData()
            .Where(a => a.AttributeType.Name == "JsonSerializableAttribute")
            .Select(a => (Type)a.ConstructorArguments[0].Value!));

        while (pending.TryPop(out var type))
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            if (!seen.Add(type)) continue;
            if (type.IsEnum)
            {
                enums.Add(type);
                continue;
            }

            var info = options.GetTypeInfo(type);
            foreach (var property in info.Properties) pending.Push(property.PropertyType);
            if (info.ElementType is { } element) pending.Push(element);
            if (info.KeyType is { } key) pending.Push(key);
        }

        var data = new TheoryData<Type>();
        foreach (var e in enums) data.Add(e);
        return data;
    }

    [Fact]
    public void Envelope_ReachesTheKnownEnums()
    {
        var names = EnvelopeEnums().Select(row => row.Data.Name).ToList();

        // A guard on the walk itself: these two were PascalCase before the freeze.
        Assert.Contains("VersionStatus", names);
        Assert.Contains("UpdateStrategy", names);
    }

    [Theory]
    [MemberData(nameof(EnvelopeEnums))]
    public void Enums_AreCamelCaseStrings(Type enumType)
    {
        var info = OwnerJsonContext.WireOptions.GetTypeInfo(enumType);
        foreach (var value in Enum.GetValues(enumType))
        {
            var json = JsonSerializer.Serialize(value, info);
            Assert.True(json.Length > 2 && json[0] == '"' && char.IsLower(json[1]),
                $"{enumType.Name}.{value} is written as {json}; the --json wire uses camelCase string enums.");
            Assert.Equal(value, JsonSerializer.Deserialize(json, info));
        }
    }

    [Fact]
    public void Json_Apostrophes_AndNonAscii_AreNotEscaped()
    {
        var stdout = new StringWriter();
        new ResultWriter(stdout, new StringWriter(), json: true).Write("status",
            ServiceResult<string>.Fail(ExitCodes.Failure, "test.code", "Can't open 'Données <&>'.", "run 'patchsync status'"),
            static (_, _) => { });

        var text = stdout.ToString();
        Assert.DoesNotContain(@"\u0027", text);
        Assert.DoesNotContain(@"\u00E9", text);
        Assert.Contains("\"message\":\"Can't open 'Données <&>'.\"", text);
        Assert.Contains("\"hint\":\"run 'patchsync status'\"", text);
    }

    [Fact]
    public void Json_ControlCharacters_AreStillEscaped()
    {
        var stdout = new StringWriter();
        new ResultWriter(stdout, new StringWriter(), json: true).Write("status",
            ServiceResult<string>.Success("a\u001b[31mb\nc\"d"), static (_, _) => { });

        var text = stdout.ToString().TrimEnd('\r', '\n');
        Assert.DoesNotContain('\u001b', text);
        Assert.DoesNotContain('\n', text);
        using var doc = JsonDocument.Parse(text);
        Assert.Equal("a\u001b[31mb\nc\"d", doc.RootElement.GetProperty("data").GetString());
    }
}
