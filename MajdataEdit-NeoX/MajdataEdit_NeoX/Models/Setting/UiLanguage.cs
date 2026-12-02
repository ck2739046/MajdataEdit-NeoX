using MajdataEdit_NeoX.Lang;
using PropertyModels.ComponentModel;
using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MajdataEdit_NeoX.Models.Setting;

/// <summary>设置界面里可选的界面语言。</summary>
// 选项名用各自语言的自称：en-US.json 和 zh-CN.json 里同值，不随界面语言翻译。
[JsonConverter(typeof(UiLanguageJsonConverter))]
public enum UiLanguage
{
    [EnumDisplayName(LangKeys.Lang_English)]
    English,

    [EnumDisplayName(LangKeys.Lang_ChineseSimplified)]
    ChineseSimplified,
}

public static class UiLanguageExtensions
{
    public static string ToCultureName(this UiLanguage language) =>
        language == UiLanguage.ChineseSimplified ? "zh-CN" : "en-US";
}

/// <summary>把界面语言存成 culture 名（"en-US"/"zh-CN"），旧 Settings.json 仍可读。</summary>
public sealed class UiLanguageJsonConverter : JsonConverter<UiLanguage>
{
    public override UiLanguage Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number))
            return number == 1 ? UiLanguage.ChineseSimplified : UiLanguage.English;

        return reader.GetString() is "zh-CN" or "ChineseSimplified" ? UiLanguage.ChineseSimplified : UiLanguage.English;
    }

    public override void Write(Utf8JsonWriter writer, UiLanguage value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToCultureName());
}
