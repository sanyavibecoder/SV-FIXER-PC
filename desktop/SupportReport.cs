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
        body.Append("SV FIXER PC, отчёт для поддержки\n");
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
        text = Ipv4().Replace(text, match => Shown(match.Value) ? match.Value : match.Groups[1].Value + ".x");
        return text.Length > MaxLine ? text[..MaxLine] + "…" : text;
    }

    // Локальные адреса и известные публичные DNS ничего не говорят о человеке, а для разбора нужны целиком.
    private static readonly HashSet<string> PublicDns =
        ["1.1.1.1", "1.0.0.1", "8.8.8.8", "8.8.4.4", "9.9.9.9", "149.112.112.112", "77.88.8.8", "77.88.8.1"];

    private static bool Shown(string address)
    {
        if (PublicDns.Contains(address)) return true;
        var parts = address.Split('.').Select(part => int.TryParse(part, out int value) ? value : -1).ToArray();
        return parts[0] is 127 or 10 || (parts[0] == 192 && parts[1] == 168) ||
            (parts[0] == 172 && parts[1] is >= 16 and <= 31) || (parts[0] == 169 && parts[1] == 254);
    }

    private static string Hide(string text, string secret, string replacement) =>
        secret.Length < 3 ? text : text.Replace(secret, replacement, StringComparison.OrdinalIgnoreCase);

    // Невидимые знаки и переключатели направления текста, которыми можно подменить вид строки.
    private static bool IsHidden(char c) =>
        c is '​' or '‌' or '‍' or '‎' or '‏' or '⁠' or '﻿' or '­' ||
        c is >= '‪' and <= '‮' || c is >= '⁦' and <= '⁩';
}
