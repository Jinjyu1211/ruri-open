using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text.Json;

namespace Ruri.Quests.Data;

/// <summary>Data that does not have the expected shape; the message names the place.</summary>
internal sealed class QuestDataException(string message) : Exception(message);

/// <summary>Reads one JSON object; <see cref="Finish"/> rejects every key that was not read.</summary>
internal sealed class JsonObjectReader
{
    private readonly Dictionary<string, JsonElement> fields = new(StringComparer.Ordinal);

    public JsonObjectReader(JsonElement element, string path)
    {
        Path = path;
        if (element.ValueKind != JsonValueKind.Object)
            throw new QuestDataException($"{path}：应为对象");
        foreach (var property in element.EnumerateObject())
        {
            if (!fields.TryAdd(property.Name, property.Value))
                throw new QuestDataException($"{path}：字段 {property.Name} 重复");
        }
    }

    public string Path { get; }

    public void Finish()
    {
        if (fields.Count > 0)
            throw new QuestDataException($"{Path}：未知字段 {string.Join("、", fields.Keys.Order(StringComparer.Ordinal))}");
    }

    public bool Take(string name, out JsonElement element) => fields.Remove(name, out element);

    public JsonElement Require(string name) =>
        Take(name, out var element) ? element : throw new QuestDataException($"{Path}：缺少字段 {name}");

    public string At(string name) => Path.Length == 0 ? name : $"{Path}.{name}";

    public bool? Bool(string name) => Take(name, out var element)
        ? element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Bad(At(name), "布尔值", element),
        }
        : null;

    public uint? UInt(string name) => Take(name, out var element) ? AsUInt(element, At(name)) : null;

    public uint RequireUInt(string name) => AsUInt(Require(name), At(name));

    public int? Int(string name) => Take(name, out var element) ? AsInt(element, At(name)) : null;

    public int RequireInt(string name) => AsInt(Require(name), At(name));

    public float? Float(string name) => Take(name, out var element) ? AsFloat(element, At(name)) : null;

    public float RequireFloat(string name) => AsFloat(Require(name), At(name));

    public string? Text(string name) => Take(name, out var element) ? AsText(element, At(name)) : null;

    public string RequireText(string name) => AsText(Require(name), At(name));

    public Vector3? Vector(string name) => Take(name, out var element) ? AsVector(element, At(name)) : null;

    public Vector3 RequireVector(string name) => AsVector(Require(name), At(name));

    public T? Enum<T>(string name) where T : struct, Enum =>
        Take(name, out var element) ? EnumNames<T>.Parse(AsText(element, At(name)), At(name)) : null;

    public T RequireEnum<T>(string name) where T : struct, Enum =>
        EnumNames<T>.Parse(RequireText(name), At(name));

    public IReadOnlyList<uint> UInts(string name) => List(name, AsUInt);

    public IReadOnlyList<int> Ints(string name) => List(name, AsInt);

    public IReadOnlyList<string> Texts(string name) => List(name, AsText);

    /// <summary>Empty when the key is absent.</summary>
    public IReadOnlyList<T> List<T>(string name, Func<JsonElement, string, T> read) =>
        Take(name, out var element) ? ReadList(element, At(name), read) : [];

    public IReadOnlyList<T> RequireList<T>(string name, Func<JsonElement, string, T> read) =>
        ReadList(Require(name), At(name), read);

    /// <summary>Null when the key is absent.</summary>
    public T? Nested<T>(string name, Func<JsonElement, string, T> read) where T : class =>
        Take(name, out var element) ? read(element, At(name)) : null;

    public static T[] ReadList<T>(JsonElement element, string path, Func<JsonElement, string, T> read)
    {
        if (element.ValueKind != JsonValueKind.Array)
            throw Bad(path, "数组", element);
        var result = new T[element.GetArrayLength()];
        for (var index = 0; index < result.Length; index++)
            result[index] = read(element[index], $"{path}[{index.ToString(CultureInfo.InvariantCulture)}]");
        return result;
    }

    public static uint AsUInt(JsonElement element, string path) =>
        element.ValueKind == JsonValueKind.Number && element.TryGetUInt32(out var value) ? value : throw Bad(path, "非负整数", element);

    public static int AsInt(JsonElement element, string path) =>
        element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var value) ? value : throw Bad(path, "整数", element);

    public static float AsFloat(JsonElement element, string path) =>
        element.ValueKind == JsonValueKind.Number && element.TryGetSingle(out var value) && float.IsFinite(value)
            ? value
            : throw Bad(path, "数字", element);

    public static string AsText(JsonElement element, string path) =>
        element.ValueKind == JsonValueKind.String && element.GetString() is { Length: > 0 } value
            ? value
            : throw Bad(path, "非空文本", element);

    public static Vector3 AsVector(JsonElement element, string path)
    {
        var parts = ReadList(element, path, AsFloat);
        return parts.Length == 3
            ? new Vector3(parts[0], parts[1], parts[2])
            : throw new QuestDataException($"{path}：坐标应有 3 个数");
    }

    public static QuestDataException Bad(string path, string expected, JsonElement element) =>
        new($"{path}：应为{expected}，实际是 {element.ValueKind}");
}

/// <summary>Data file spelling of enum members.</summary>
internal static class EnumNames<T> where T : struct, Enum
{
    private static readonly Dictionary<string, T> Values = System.Enum.GetValues<T>()
        .ToDictionary(static value => Spelling(value.ToString()), StringComparer.Ordinal);

    public static T Parse(string name, string path) =>
        Values.TryGetValue(name, out var value) ? value : throw new QuestDataException($"{path}：未知取值 {name}");

    private static string Spelling(string member) => (typeof(T).Name, member) switch
    {
        (nameof(Model.QuestCombatItemCondition), nameof(Model.QuestCombatItemCondition.HealthPercent)) => "Health%",
        (nameof(Model.QuestItemQuality), nameof(Model.QuestItemQuality.HighQuality)) => "HQ",
        _ => member,
    };
}
