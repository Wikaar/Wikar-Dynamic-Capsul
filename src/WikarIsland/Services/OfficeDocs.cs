using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace WikarIsland.Services;

/// <summary>
/// Документы голосом: «Капсула, открой офис и напиши извинительную записку на немецком для учительницы».
/// Текст пишет мозг Капсулки (инструмент write_document), здесь — сохранить его в .docx и открыть
/// в том офисе, что стоит на ПК (Word, LibreOffice, OpenOffice; без офиса — WordPad).
/// Потом голосом: распечатать или сохранить в PDF. Ничего не отправляется само — проверяет и печатает пользователь.
/// </summary>
public static class OfficeDocs
{
    /// <summary>Папка документов Капсулы: «Документы\Капсула».</summary>
    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Капсула");

    /// <summary>Последний созданный документ — для «распечатай» и «сохрани в PDF».</summary>
    public static string? Last { get; private set; }

    /// <summary>Сохранить текст как .docx и открыть. Возвращает ответ для ИИ.</summary>
    public static string Write(string title, string text)
    {
        text = (text ?? "").Replace("\r\n", "\n").Trim();
        if (text.Length == 0) return "Ошибка: пустой текст документа";
        title = string.IsNullOrWhiteSpace(title) ? "Документ" : title.Trim();

        Directory.CreateDirectory(Folder);
        string path = Path.Combine(Folder, $"{SafeName(title)} {DateTime.Now:yyyy-MM-dd HH-mm}.docx");
        SaveDocx(path, text);
        Last = path;
        ShellHelper.Open(path);
        App.LogVoice($"  документ: {path}");

        int gaps = Regex.Matches(text, @"\[[^\]\n]{1,60}\]").Count;
        return "Документ создан и открыт: " + Path.GetFileName(path) + " (папка «Документы\\Капсула»). " +
               (gaps > 0 ? $"В нём {gaps} пропуск(ов) в квадратных скобках — скажи пользователю, что их нужно заполнить. " : "") +
               "Коротко скажи пользователю, что документ открыт и его стоит проверить перед печатью. Текст документа вслух не читай.";
    }

    /// <summary>Действие с последним документом: print — на принтер по умолчанию, pdf — сохранить рядом в PDF, open, folder.</summary>
    public static async Task<string> ActionAsync(string action)
    {
        if (Last == null || !File.Exists(Last)) return "Документов, созданных Капсулой, пока нет — сначала нужно написать документ";
        switch (action)
        {
            case "print":
                Process.Start(new ProcessStartInfo(Last) { Verb = "print", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
                return "Документ отправлен на принтер по умолчанию";
            case "pdf":
                string? pdf = await ToPdfAsync(Last);
                if (pdf == null) return "Не получилось сохранить в PDF: нужен LibreOffice, OpenOffice или Microsoft Word. Можно сохранить вручную: Файл → Экспорт в PDF";
                ShellHelper.ShowInExplorer(pdf);
                return "PDF сохранён рядом с документом: " + Path.GetFileName(pdf);
            case "folder":
                ShellHelper.ShowInExplorer(Last);
                return "Папка с документом открыта";
            default:
                ShellHelper.Open(Last);
                return "Документ открыт";
        }
    }

    // ---------- PDF ----------

    private static async Task<string?> ToPdfAsync(string docx)
    {
        string pdf = Path.ChangeExtension(docx, ".pdf");
        string? soffice = FindSoffice();
        if (soffice != null)
        {
            try
            {
                using Process? p = Process.Start(new ProcessStartInfo(soffice,
                    $"--headless --convert-to pdf --outdir \"{Path.GetDirectoryName(docx)}\" \"{docx}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                if (p != null) await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
                if (File.Exists(pdf)) return pdf;
            }
            catch (Exception ex)
            {
                App.LogError(ex);
            }
        }
        return await Task.Run(() => WordToPdf(docx, pdf));
    }

    /// <summary>LibreOffice или OpenOffice (у обоих soffice.exe понимает --convert-to).</summary>
    private static string? FindSoffice()
    {
        string[] roots =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        };
        foreach (string root in roots.Where(r => r.Length > 0))
        {
            foreach (string dir in new[] { "LibreOffice", "OpenOffice", "OpenOffice 4" })
            {
                string exe = Path.Combine(root, dir, "program", "soffice.exe");
                if (File.Exists(exe)) return exe;
            }
        }
        return null;
    }

    /// <summary>Microsoft Word через COM: открыть невидимо, экспортировать в PDF, закрыть.</summary>
    private static string? WordToPdf(string docx, string pdf)
    {
        Type? type = Type.GetTypeFromProgID("Word.Application");
        if (type == null) return null;
        dynamic? word = null;
        try
        {
            word = Activator.CreateInstance(type);
            if (word == null) return null;
            word.Visible = false;
            dynamic doc = word.Documents.Open(docx, false, true); // ConfirmConversions: нет, ReadOnly: да
            doc.ExportAsFixedFormat(pdf, 17);                    // 17 = wdExportFormatPDF
            doc.Close(false);
            return File.Exists(pdf) ? pdf : null;
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            return null;
        }
        finally
        {
            try { word?.Quit(false); } catch { }
        }
    }

    // ---------- .docx ----------

    private static string SafeName(string title)
    {
        string name = new(title.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? ' ' : c).ToArray());
        name = Regex.Replace(name, @"\s+", " ").Trim();
        return name.Length > 60 ? name[..60].Trim() : name;
    }

    /// <summary>Простой .docx: каждая строка — абзац, пустая строка — пустой абзац; Arial 12, поля 2,5 см.</summary>
    private static void SaveDocx(string path, string text)
    {
        var body = new StringBuilder();
        foreach (string line in text.Split('\n'))
        {
            string l = line.TrimEnd();
            if (l.Length == 0)
            {
                body.Append("<w:p/>");
                continue;
            }
            body.Append("<w:p><w:r><w:t xml:space=\"preserve\">").Append(SecurityElement.Escape(l)).Append("</w:t></w:r></w:p>");
        }

        const string contentTypes =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
            "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
            "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
            "<Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/>" +
            "<Override PartName=\"/word/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml\"/>" +
            "</Types>";
        const string rels =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/>" +
            "</Relationships>";
        const string docRels =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>" +
            "</Relationships>";
        const string styles =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<w:styles xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\">" +
            "<w:docDefaults><w:rPrDefault><w:rPr><w:rFonts w:ascii=\"Arial\" w:hAnsi=\"Arial\" w:cs=\"Arial\" w:eastAsia=\"Arial\"/>" +
            "<w:sz w:val=\"24\"/><w:szCs w:val=\"24\"/></w:rPr></w:rPrDefault>" +
            "<w:pPrDefault><w:pPr><w:spacing w:after=\"0\" w:line=\"276\" w:lineRule=\"auto\"/></w:pPr></w:pPrDefault></w:docDefaults>" +
            "</w:styles>";
        string document =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>" +
            body +
            "<w:sectPr><w:pgSz w:w=\"11906\" w:h=\"16838\"/>" + // A4
            "<w:pgMar w:top=\"1417\" w:right=\"1417\" w:bottom=\"1134\" w:left=\"1417\" w:header=\"708\" w:footer=\"708\" w:gutter=\"0\"/>" +
            "</w:sectPr></w:body></w:document>";

        using FileStream fs = File.Create(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        void Add(string name, string content)
        {
            using Stream s = zip.CreateEntry(name).Open();
            byte[] bytes = new UTF8Encoding(false).GetBytes(content);
            s.Write(bytes, 0, bytes.Length);
        }
        Add("[Content_Types].xml", contentTypes);
        Add("_rels/.rels", rels);
        Add("word/_rels/document.xml.rels", docRels);
        Add("word/document.xml", document);
        Add("word/styles.xml", styles);
    }
}
