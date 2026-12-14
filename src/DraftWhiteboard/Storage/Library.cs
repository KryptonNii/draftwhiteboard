using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Media;

namespace DraftWhiteboard.Storage;

/// <summary>一个笔记文件（内含任意多页无限画布）。</summary>
public sealed class NoteFile
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime Created { get; set; }
}

/// <summary>
/// 文件库：管理所有笔记文件的清单、当前打开的是哪个，以及全局的笔设置。
///
/// 磁盘布局（默认 %LOCALAPPDATA%\DraftWhiteboard）：
///   library.json                 文件清单 + 当前文件 + 笔的颜色/粗细
///   files\{id}\notebook.json     该文件的页面顺序、每页视口
///   files\{id}\page-{id}.isf     每页的墨迹
///   files\{id}\page-{id}.images  每页的图片与布局
/// 每个文件是一个独立文件夹，删除文件 = 删除它的文件夹。
/// </summary>
public sealed class Library
{
    private sealed class Meta
    {
        public string Current { get; set; } = "";
        public int NextNumber { get; set; } = 1;
        public int ColorIndex { get; set; }
        public string CustomColor { get; set; } = "#FFE91E63";
        public int SizeIndex { get; set; } = 1;
        public List<NoteFile> Files { get; set; } = new List<NoteFile>();
    }

    private readonly string _root;
    private int _nextNumber = 1;

    public List<NoteFile> Files { get; } = new List<NoteFile>();
    public NoteFile Current { get; private set; } = null!;

    /// <summary>0–5 为预设色，6 为自定义色。</summary>
    public int ColorIndex { get; set; }
    public Color CustomColor { get; set; } = Color.FromRgb(0xE9, 0x1E, 0x63);
    public int SizeIndex { get; set; } = 1;

    public Library()
    {
        _root = NotebookStore.ResolveDirectory();
    }

    private string MetaPath => Path.Combine(_root, "library.json");
    private string FilesRoot => Path.Combine(_root, "files");

    public string DirectoryOf(NoteFile file) => Path.Combine(FilesRoot, file.Id);

    public void Load()
    {
        Directory.CreateDirectory(FilesRoot);

        Meta meta = new Meta();
        try
        {
            if (File.Exists(MetaPath))
                meta = JsonSerializer.Deserialize<Meta>(File.ReadAllText(MetaPath)) ?? new Meta();
        }
        catch (Exception)
        {
            meta = new Meta();
        }

        // 清单里有、但文件夹已被手动删掉的：直接从清单移除。
        foreach (NoteFile f in meta.Files)
        {
            if (string.IsNullOrWhiteSpace(f.Id) || Files.Any(x => x.Id == f.Id)) continue;
            if (Directory.Exists(Path.Combine(FilesRoot, f.Id))) Files.Add(f);
        }

        // 文件夹在、但清单里没有的（清单损坏/丢失）：找回来。
        foreach (string dir in Directory.GetDirectories(FilesRoot))
        {
            string id = Path.GetFileName(dir);
            if (Files.Any(x => x.Id == id)) continue;
            if (!NotebookStore.SavedPages(dir).Any()) continue;
            DateTime created = Directory.GetCreationTime(dir);
            Files.Add(new NoteFile { Id = id, Name = "恢复的笔记 " + created.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture), Created = created });
        }

        _nextNumber = Math.Max(1, meta.NextNumber);
        ColorIndex = Math.Clamp(meta.ColorIndex, 0, 6);
        SizeIndex = Math.Clamp(meta.SizeIndex, 0, 2);
        try
        {
            CustomColor = (Color)ColorConverter.ConvertFromString(meta.CustomColor);
        }
        catch (Exception)
        {
            // 保持默认自定义色
        }

        NoteFile? current = Files.FirstOrDefault(f => f.Id == meta.Current) ?? Files.LastOrDefault();
        Current = current ?? Create();
        Save();
    }

    /// <summary>新建一个空白文件并设为当前文件。</summary>
    public NoteFile Create()
    {
        var file = new NoteFile
        {
            Id = Guid.NewGuid().ToString("N").Substring(0, 12),
            Name = "笔记 " + _nextNumber.ToString(CultureInfo.InvariantCulture),
            Created = DateTime.Now
        };
        _nextNumber++;
        Directory.CreateDirectory(DirectoryOf(file));
        Files.Add(file);
        Current = file;
        Save();
        return file;
    }

    public void SetCurrent(NoteFile file)
    {
        Current = file;
        Save();
    }

    /// <summary>
    /// 永久删除一个文件（整个文件夹）。若删的是当前文件，Current 会切到相邻文件；
    /// 一个都不剩时自动新建一个空白文件。
    /// </summary>
    public void Delete(NoteFile file)
    {
        int index = Files.IndexOf(file);
        if (index < 0) return;
        Files.RemoveAt(index);

        try
        {
            string dir = DirectoryOf(file);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        catch (Exception)
        {
            // 删不掉（被占用）也不阻塞：清单里已经移除，文件夹下次启动时若仍有墨迹会被找回
        }

        if (ReferenceEquals(Current, file))
        {
            if (Files.Count == 0) Create();
            else Current = Files[Math.Min(index, Files.Count - 1)];
        }
        Save();
    }

    /// <summary>文件最后一次保存的时间（用于列表显示）。</summary>
    public DateTime LastModified(NoteFile file)
    {
        try
        {
            string dir = DirectoryOf(file);
            DateTime latest = file.Created;
            foreach (string f in Directory.EnumerateFileSystemEntries(dir))
            {
                DateTime t = File.GetLastWriteTime(f);
                if (t > latest) latest = t;
            }
            return latest;
        }
        catch (Exception)
        {
            return file.Created;
        }
    }

    public void Save()
    {
        try
        {
            var meta = new Meta
            {
                Current = Current?.Id ?? "",
                NextNumber = _nextNumber,
                ColorIndex = ColorIndex,
                CustomColor = CustomColor.ToString(CultureInfo.InvariantCulture),
                SizeIndex = SizeIndex,
                Files = Files
            };
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(meta, new JsonSerializerOptions { WriteIndented = true });
            string tmp = MetaPath + ".tmp";
            File.WriteAllBytes(tmp, json);
            File.Move(tmp, MetaPath, true);
        }
        catch (Exception)
        {
            // 清单写失败不影响笔迹本身；下次启动会按文件夹重建
        }
    }
}
