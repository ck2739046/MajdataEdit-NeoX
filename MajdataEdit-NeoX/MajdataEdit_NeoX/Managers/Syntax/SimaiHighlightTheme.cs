using System.Collections.Generic;
using TextMateSharp.Internal.Themes;
using TextMateSharp.Themes;

namespace MajdataEdit_NeoX.Managers.Syntax;

/// <summary>
/// simai 专用配色。不 include 基础主题：TextMateSharp 只解析一层 include，
/// dark_plus 内部的 dark_vs 不会生效，HS/SV、独立时长等会退回默认前景。
/// </summary>
internal static class SimaiHighlightTheme
{
    public static IRawTheme Create() => new ThemeRaw
    {
        ["name"] = "MajdataEdit Classic",
        ["tokenColors"] = new List<IRawThemeSetting>
        {
            Rule("comment.line.double-pipe.simai", "#6A9955"),
            Rule("keyword.control.end.simai", "#C586C0"),
            Rule("entity.name.tag.hs.simai", "#569CD6"),
            Rule("meta.bpm.simai", "#FFF036"),
            Rule("constant.numeric.bpm-value.simai", "#FFF036"),
            Rule("punctuation.definition.bpm.begin.simai", "#FFFFFF"),
            Rule("punctuation.definition.bpm.end.simai", "#FFFFFF"),
            Rule("meta.measure.simai", "#DA70D6"),
            Rule("support.function.measure-value.simai", "#DA70D6"),
            Rule("punctuation.definition.measure.begin.simai", "#FFFFFF"),
            Rule("punctuation.definition.measure.end.simai", "#FFFFFF"),
            Rule("constant.numeric.duration-value.simai", "#B5CEA8"),
            Rule("keyword.operator.duration-separator.simai", "#D4D4D4"),
            Rule("entity.name.variable.tap.simai", "#9CDCFE"),
            Rule("entity.name.variable.tap-double.simai", "#9CDCFE"),
            Rule("entity.name.class.hold.simai", "#4EC9B0"),
            Rule("entity.name.type.touch.simai", "#B5CEA8"),
            Rule("entity.name.type.touch-hold.simai", "#B5CEA8"),
            Rule("entity.name.function.slidecode.simai", "#DCDCAA"),
            Rule("entity.name.function.slidecode-star.simai", "#DCDCAA"),
            Rule("entity.name.function.slidecode-break.simai", "#DCDCAA"),
            Rule("entity.name.function.slide-star.simai", "#DCDCAA"),
            Rule("entity.name.function.slide.simai", "#DCDCAA"),
            Rule("keyword.operator.each.simai", "#FFFFFF"),
            Rule("keyword.operator.pseudo-each.simai", "#D88164"),
            Rule("keyword.operator.modifier.simai", "#D88164"),
        },
    };

    private static IRawThemeSetting Rule(string scope, string foreground) => new ThemeRaw
    {
        ["scope"] = scope,
        ["settings"] = new ThemeRaw { ["foreground"] = foreground },
    };
}
