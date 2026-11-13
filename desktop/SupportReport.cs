using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ronet111;

/// <summary>
/// Отчёт для поддержки: только обычный текст. Приложение само собирает его из своих данных и чистит,
/// поэтому в него нельзя подсунуть исполняемое содержимое: управляющие символы и скрытые знаки убираются,
/// длина строк и общий размер ограничены, личные данные (имя пользователя, компьютера, IP) скрываются.
/// </summary>
internal static partial class SupportReport
{
    internal const int MaxBytes = 48 * 1024;
    internal const int MaxLine = 300;

    [GeneratedRegex(@"\b(\d{1,3}\.\d{1,3}\.\d{1,3})\.\d{1,3}\b")]
    private static partial Regex Ipv4();

    /// <summary>Собирает итоговый текст: заголовок, разделы, контрольная сумма в конце.</summary>
    internal static string Build(IEnumerable<(string Title, IEnumerable<string> Lines)> sections)
    {
        var body = new StringBuilder();
        body.Append("SV FIXER PC · отчёт для поддержки (обычный текст)\n");
        foreach (var (title, lines) in sections)
        {
            body.Append("\n== ").Append(Clean(title)).Append(" ==\n");
            foreach (string line in lines)
            {
                foreach (string part in line.Split('\n'))
                {
                    string clean = Clean(part);
                    if (clean.Length > 0) body.Append(clean).Append('\n');
                }
            }
        }

        string text = body.ToString();
        if (Encoding.UTF8.GetByteCount(text) > MaxBytes)
        {
            // Оставляем начало: самые свежие записи журнала идут первыми.
            var bytes = Encoding.UTF8.GetBytes(text).AsSpan(0, MaxBytes);
            text = Encoding.UTF8.GetString(bytes).TrimEnd('�') + "\n[отчёт обрезан по размеру]\n";
        }
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
        return text + "\nКонтрольная сумма: " + hash + "\n";
    }

    /// <summary>Одна строка без управляющих и скрытых символов, без личных данных, не длиннее MaxLine.</summary>
    internal static string Clean(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (c == '\t') builder.Append(' ');
            else if (char.IsControl(c) || IsHidden(c)) continue;
            else builder.Append(c);
        }
        string text = builder.ToString().Trim();
        text = Hide(text, Environment.UserName, "<пользователь>");
        text = Hide(text, Environment.MachineName, "<компьютер>");
        text = Ipv4().Replace(text, "$1.x");
        return text.Length > MaxLine ? text[..MaxLine] + "…" : text;
    }

    private static string Hide(string text, string secret, string replacement) =>
        secret.Length < 3 ? text : text.Replace(secret, replacement, StringComparison.OrdinalIgnoreCase);

    // Невидимые знаки и переключатели направления текста, которыми можно подменить вид строки.
    private static bool IsHidden(char c) =>
        c is '​' or '‌' or '‍' or '‎' or '‏' or '⁠' or '﻿' or '­' ||
        c is >= '‪' and <= '‮' || c is >= '⁦' and <= '⁩';
}
