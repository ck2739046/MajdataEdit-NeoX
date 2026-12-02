using System;
using System.Globalization;
using System.Numerics;

namespace MajdataEdit_NeoX.Models.Fumen;

// 从 neo 的 Utils/BpmMeasureCalculator.cs 移植：按谱面文本算某偏移处已完成的小节数。
// BPM 只影响每拍时长，小节长度只看 `{n}`；`||s7/8` 只是显示用拍号，与播放时值无关，不参与计算。
internal static class MeasureLocator
{
    public readonly struct Fraction
    {
        public readonly BigInteger Num;
        public readonly BigInteger Den;

        public Fraction(BigInteger num, BigInteger den)
        {
            if (den == 0)
                den = 1;
            if (den < 0)
            {
                num = -num;
                den = -den;
            }

            var gcd = BigInteger.GreatestCommonDivisor(BigInteger.Abs(num), den);
            if (gcd > 1)
            {
                num /= gcd;
                den /= gcd;
            }

            Num = num;
            Den = den;
        }

        public static Fraction Zero => new(0, 1);

        public static Fraction operator +(in Fraction left, in Fraction right)
            => new(left.Num * right.Den + right.Num * left.Den, left.Den * right.Den);

        public BigInteger Whole => Num >= 0 ? Num / Den : BigInteger.Zero;

        public bool IsZero => Num.IsZero;

        // 整数只写整数部分，非整数一律写成分数（1/2、1/4 也不转小数）
        public string ToMeasureString()
        {
            var whole = Whole;
            var fraction = new Fraction(Num - whole * Den, Den);
            if (fraction.IsZero)
                return whole.ToString(CultureInfo.InvariantCulture);

            return string.Create(CultureInfo.InvariantCulture, $"{whole} + {fraction.Num}/{fraction.Den}");
        }
    }

    public static Fraction ComputeMeasureAtOffset(string text, int offset)
    {
        var position = Fraction.Zero;
        long currentDiv = 4;
        var limit = Math.Clamp(offset, 0, text.Length);
        var i = 0;

        while (i < limit)
        {
            var ch = text[i];

            if (ch == '|' && i + 1 < text.Length && text[i + 1] == '|')
            {
                var lineEnd = text.IndexOf('\n', i);
                i = lineEnd == -1 ? limit : Math.Min(lineEnd, limit);
                continue;
            }

            if (ch == '{')
            {
                var end = text.IndexOf('}', i);
                if (end != -1 && end < limit)
                {
                    var value = text.AsSpan(i + 1, end - i - 1).Trim();
                    if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var division) && division != 0)
                        currentDiv = division;
                    i = end + 1;
                    continue;
                }
            }

            if (ch == ',')
                position += new Fraction(1, currentDiv);

            i++;
        }

        return position;
    }
}
