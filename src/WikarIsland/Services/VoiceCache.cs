using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace WikarIsland.Services;

/// <summary>
/// Кэш озвученных коротких фраз на диске («Слушаю, сэр», «Готово, сэр»): второй раз фраза звучит мгновенно,
/// без сети и без расхода лимита Fish Audio. Ключ — голос, его настройки и сам текст, поэтому смена голоса,
/// скорости или обращения просто даёт новые файлы. Старые файлы удаляются, когда их больше MaxFiles.
/// </summary>
public static class VoiceCache
{
    /// <summary>Длиннее — не кэшируем: длинные ответы почти не повторяются.</summary>
    public const int MaxLength = 80;
    private const int MaxFiles = 300;

    private static string Dir => Path.Combine(AppSettings.DataDir, "voice-cache");

    private static string FileFor(string identity, string text)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity + "\n" + text.Trim()));
        return Path.Combine(Dir, Convert.ToHexString(hash, 0, 16).ToLowerInvariant() + ".mp3");
    }

    public static bool Fits(string text) => text.Length > 0 && text.Length <= MaxLength;

    public static byte[]? Get(string identity, string text)
    {
        if (!Fits(text)) return null;
        try
        {
            string file = FileFor(identity, text);
            if (!File.Exists(file)) return null;
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow); // недавно звучавшие не удаляются при чистке
            byte[] mp3 = File.ReadAllBytes(file);
            return mp3.Length >= 200 ? mp3 : null;
        }
        catch
        {
            return null;
        }
    }

    public static void Put(string identity, string text, byte[] mp3)
    {
        if (!Fits(text) || mp3.Length < 200) return;
        try
        {
            Directory.CreateDirectory(Dir);
            string file = FileFor(identity, text);
            string temp = file + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllBytes(temp, mp3);
            File.Move(temp, file, true);
            Trim();
        }
        catch
        {
            // не сохранили — в следующий раз синтезируем заново
        }
    }

    private static void Trim()
    {
        FileInfo[] files = new DirectoryInfo(Dir).GetFiles("*.mp3");
        if (files.Length <= MaxFiles) return;
        foreach (FileInfo f in files.OrderBy(f => f.LastWriteTimeUtc).Take(files.Length - MaxFiles))
        {
            try
            {
                f.Delete();
            }
            catch
            {
                // файл занят — удалим в следующий раз
            }
        }
    }
}
