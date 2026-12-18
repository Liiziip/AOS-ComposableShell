using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Windows.Data.Json;
using Windows.Storage;
using ComposableShell.Controls;

namespace ComposableShell
{
    /// <summary>
    /// 固定到开始屏幕的一条磁贴数据（对应 zStart 里的 StartUI.ITileData / PinsTileDataCollection 条目）。
    /// 只存"哪个应用 + 名字 + 尺寸 + 位置"，图标在启动时按 AUMID 重新从系统解析。
    /// </summary>
    internal sealed class PinnedTileData
    {
        public string Aumid { get; set; }
        public string DisplayName { get; set; }
        public string Size { get; set; } = "Medium";
        public int Order { get; set; }
        /// <summary>磁贴底色（ARGB，0 表示未缓存，启动时回退估算色）。</summary>
        public int Color { get; set; }
        /// <summary>可用的尺寸位掩码（1=Small,2=Medium,4=Wide,8=Large；0 表示未缓存）。</summary>
        public int Mask { get; set; }
        /// <summary>所在分组序号（_groups 的下标）。</summary>
        public int Group { get; set; }
        /// <summary>在 6 列小格网格里的列（0..5）。</summary>
        public int Col { get; set; }
        /// <summary>在 6 列小格网格里的行（从 0 起，可留空洞）。</summary>
        public int Row { get; set; }
    }

    /// <summary>开始屏幕的一个分组：目前只有名字，磁贴位置由 PinnedTileData 的 Group/Col/Row 表达。</summary>
    internal sealed class PinnedGroupData
    {
        public string Name { get; set; } = string.Empty;
    }

    /// <summary>开始屏幕的完整布局（分组顺序 + 每个磁贴的分组/坐标）。</summary>
    internal sealed class PinLayout
    {
        public List<PinnedGroupData> Groups { get; set; } = new List<PinnedGroupData>();
        public List<PinnedTileData> Tiles { get; set; } = new List<PinnedTileData>();
    }

    /// <summary>
    /// 固定磁贴的持久化存储：写到 LocalFolder\pins.json（v2）。
    /// v2 结构：{"version":2,"groups":[{"name":""}],"tiles":[{"aumid","name","size","order","color","mask","group","col","row"}]}
    /// 兼容读取旧的 v1 数组格式：迁成「单个未命名分组 + 6 列网格 first-fit 排位」。
    /// </summary>
    internal static class PinStore
    {
        private const string FileName = "pins.json";
        private const string BackupFileName = "pins.json.bak";
        private const string TempFileName = "pins.json.tmp";

        // 所有写入都在同一个后台串行队列里完成；连续操作只保留最新一份待写快照。
        private static readonly object SaveQueueLock = new object();
        private static PinLayout _pendingSave;
        private static bool _writerActive;
        private static Task _writerTask = Task.FromResult(0);
        private static bool _primaryKnownGood;

        public static async Task<PinLayout> LoadAsync()
        {
            try
            {
                // 读盘前先等排队中的保存落完，避免重新加载时读到旧文件。
                await FlushAsync();
            }
            catch (Exception ex)
            {
                Diag.LogException("PinStore.FlushBeforeLoad", ex);
            }

            var primary = await TryLoadLayoutAsync(FileName);
            if (primary != null)
            {
                _primaryKnownGood = true;
                return primary;
            }

            // 主文件缺失、为空或解析失败：回退到上一次成功覆盖前留下的备份。
            _primaryKnownGood = false;
            var backup = await TryLoadLayoutAsync(BackupFileName);
            if (backup != null)
            {
                Diag.Log("PinStore.Load: primary missing or invalid; using backup");
                return backup;
            }

            Diag.Log("PinStore.Load: no usable layout; starting empty");
            return new PinLayout();
        }

        /// <summary>读取并完整解析一个布局文件；文件不存在、为空或数据不完整时返回 null。</summary>
        private static async Task<PinLayout> TryLoadLayoutAsync(string fileName)
        {
            try
            {
                var item = await ApplicationData.Current.LocalFolder.TryGetItemAsync(fileName);
                var file = item as StorageFile;
                if (file == null)
                {
                    return null;
                }

                var text = await FileIO.ReadTextAsync(file);
                if (string.IsNullOrWhiteSpace(text))
                {
                    return null;
                }

                var trimmed = text.TrimStart();
                var layout = new PinLayout();
                if (trimmed.StartsWith("["))
                {
                    LoadLegacy(trimmed, layout);
                    if (layout.Groups.Count == 0)
                    {
                        layout.Groups.Add(new PinnedGroupData { Name = string.Empty });
                    }
                    return layout;
                }

                var root = JsonObject.Parse(text);
                var hasLayoutArray = false;

                if (root.ContainsKey("groups") && root.GetNamedValue("groups").ValueType == JsonValueType.Array)
                {
                    hasLayoutArray = true;
                    foreach (var value in root.GetNamedArray("groups"))
                    {
                        if (value.ValueType != JsonValueType.Object)
                        {
                            continue;
                        }

                        var o = value.GetObject();
                        layout.Groups.Add(new PinnedGroupData
                        {
                            Name = o.GetNamedString("name", string.Empty)
                        });
                    }
                }

                if (root.ContainsKey("tiles") && root.GetNamedValue("tiles").ValueType == JsonValueType.Array)
                {
                    hasLayoutArray = true;
                    var order = 0;
                    foreach (var value in root.GetNamedArray("tiles"))
                    {
                        if (value.ValueType != JsonValueType.Object)
                        {
                            continue;
                        }

                        var o = value.GetObject();
                        layout.Tiles.Add(ReadTile(o, order));
                        order++;
                    }
                }

                // 既没有 groups 也没有 tiles 的 JSON 不是有效布局，交给备份回退处理。
                if (!hasLayoutArray)
                {
                    return null;
                }

                if (layout.Groups.Count == 0)
                {
                    layout.Groups.Add(new PinnedGroupData { Name = string.Empty });
                }

                return layout;
            }
            catch (Exception ex)
            {
                Diag.LogException("PinStore.Load(" + fileName + ")", ex);
                return null;
            }
        }

        /// <summary>
        /// 立即把快照放进串行写队列。同一时刻只有一个磁盘写入者；如果前一次还在写，
        /// 只替换“待写快照”，保证最终落盘的是最新状态，且旧快照不会后写覆盖新快照。
        /// </summary>
        public static Task SaveAsync(PinLayout layout)
        {
            var snapshot = CloneLayout(layout);

            lock (SaveQueueLock)
            {
                _pendingSave = snapshot;
                if (_writerActive)
                {
                    return _writerTask;
                }

                _writerActive = true;
                _writerTask = Task.Run((Func<Task>)WriteQueuedSavesAsync);
                return _writerTask;
            }
        }

        /// <summary>等所有已经排队的快照落盘；应用挂起前调用。</summary>
        public static async Task FlushAsync()
        {
            while (true)
            {
                Task writer;
                lock (SaveQueueLock)
                {
                    if (!_writerActive)
                    {
                        return;
                    }

                    writer = _writerTask;
                }

                await writer;
            }
        }

        private static async Task WriteQueuedSavesAsync()
        {
            while (true)
            {
                PinLayout snapshot;
                lock (SaveQueueLock)
                {
                    snapshot = _pendingSave;
                    _pendingSave = null;
                    if (snapshot == null)
                    {
                        _writerActive = false;
                        return;
                    }
                }

                try
                {
                    await WriteSnapshotAsync(snapshot);
                }
                catch (Exception ex)
                {
                    // 写失败不能把整个写入队列卡死：记录后继续处理之后的新快照。
                    Diag.LogException("PinStore.Save", ex);
                }
            }
        }

        /// <summary>先写临时文件并刷盘，再备份旧主文件、原子替换主文件；每一步失败都保留旧主文件。</summary>
        private static async Task WriteSnapshotAsync(PinLayout layout)
        {
            var json = SerializeLayout(layout);
            var bytes = new UTF8Encoding(false).GetBytes(json);
            var folder = ApplicationData.Current.LocalFolder;

            var temp = await folder.CreateFileAsync(TempFileName, CreationCollisionOption.ReplaceExisting);
            await FileIO.WriteBytesAsync(temp, bytes);
            using (var stream = await temp.OpenAsync(FileAccessMode.ReadWrite))
            {
                await stream.FlushAsync();
            }

            var existing = await folder.TryGetItemAsync(FileName) as StorageFile;
            if (existing != null)
            {
                // 只有当前主文件是上次成功读到的有效布局时才把它变成备份；
                // 否则会把坏文件复制到备份位置，覆盖掉本来可回退的好备份。
                if (_primaryKnownGood)
                {
                    try
                    {
                        var backup = await existing.CopyAsync(folder, BackupFileName, NameCollisionOption.ReplaceExisting);
                        using (var backupStream = await backup.OpenAsync(FileAccessMode.ReadWrite))
                        {
                            await backupStream.FlushAsync();
                        }
                    }
                    catch (Exception ex)
                    {
                        // 备份失败不阻断主文件的原子替换；旧主文件仍保留到替换那一刻。
                        Diag.LogException("PinStore.Backup", ex);
                    }
                }

                await temp.MoveAndReplaceAsync(existing);
            }
            else
            {
                await temp.RenameAsync(FileName, NameCollisionOption.ReplaceExisting);
            }

            _primaryKnownGood = true;
        }

        private static string SerializeLayout(PinLayout layout)
        {
            var root = new JsonObject
            {
                { "version", JsonValue.CreateNumberValue(2) }
            };

            var groups = new JsonArray();
            if (layout != null && layout.Groups != null)
            {
                foreach (var g in layout.Groups)
                {
                    groups.Add(new JsonObject
                    {
                        { "name", JsonValue.CreateStringValue((g != null ? g.Name : null) ?? string.Empty) }
                    });
                }
            }
            root["groups"] = groups;

            var tiles = new JsonArray();
            var i = 0;
            if (layout != null && layout.Tiles != null)
            {
                foreach (var t in layout.Tiles)
                {
                    if (t == null)
                    {
                        continue;
                    }

                    var o = new JsonObject
                    {
                        { "aumid", JsonValue.CreateStringValue(t.Aumid ?? string.Empty) },
                        { "name", JsonValue.CreateStringValue(t.DisplayName ?? string.Empty) },
                        { "size", JsonValue.CreateStringValue(string.IsNullOrEmpty(t.Size) ? "Medium" : t.Size) },
                        { "order", JsonValue.CreateNumberValue(i++) },
                        { "color", JsonValue.CreateNumberValue(t.Color) },
                        { "mask", JsonValue.CreateNumberValue(t.Mask) },
                        { "group", JsonValue.CreateNumberValue(t.Group) },
                        { "col", JsonValue.CreateNumberValue(t.Col) },
                        { "row", JsonValue.CreateNumberValue(t.Row) }
                    };
                    tiles.Add(o);
                }
            }
            root["tiles"] = tiles;

            return root.Stringify();
        }

        private static PinLayout CloneLayout(PinLayout source)
        {
            var copy = new PinLayout();
            if (source == null)
            {
                return copy;
            }

            if (source.Groups != null)
            {
                foreach (var g in source.Groups)
                {
                    copy.Groups.Add(new PinnedGroupData
                    {
                        Name = (g != null ? g.Name : null) ?? string.Empty
                    });
                }
            }

            if (source.Tiles != null)
            {
                foreach (var t in source.Tiles)
                {
                    if (t == null)
                    {
                        continue;
                    }

                    copy.Tiles.Add(new PinnedTileData
                    {
                        Aumid = t.Aumid,
                        DisplayName = t.DisplayName,
                        Size = t.Size,
                        Order = t.Order,
                        Color = t.Color,
                        Mask = t.Mask,
                        Group = t.Group,
                        Col = t.Col,
                        Row = t.Row
                    });
                }
            }

            return copy;
        }

        private static PinnedTileData ReadTile(JsonObject o, int fallbackOrder)
        {
            return new PinnedTileData
            {
                Aumid = o.GetNamedString("aumid", string.Empty),
                DisplayName = o.GetNamedString("name", string.Empty),
                Size = o.GetNamedString("size", "Medium"),
                Order = (int)o.GetNamedNumber("order", fallbackOrder),
                Color = (int)o.GetNamedNumber("color", 0),
                Mask = (int)o.GetNamedNumber("mask", 0),
                Group = (int)o.GetNamedNumber("group", 0),
                Col = (int)o.GetNamedNumber("col", -1),
                Row = (int)o.GetNamedNumber("row", -1)
            };
        }

        /// <summary>旧 v1：数组，只存顺序；迁移成单分组并在 6 列小格网格里按顺序 first-fit。</summary>
        private static void LoadLegacy(string text, PinLayout layout)
        {
            var tiles = new List<PinnedTileData>();
            var arr = JsonArray.Parse(text);
            var idx = 0;
            foreach (var value in arr)
            {
                if (value.ValueType != JsonValueType.Object)
                {
                    continue;
                }

                var t = ReadTile(value.GetObject(), idx);
                t.Order = idx;
                t.Group = 0;
                t.Col = -1;
                t.Row = -1;
                tiles.Add(t);
                idx++;
            }

            tiles.Sort((a, b) => a.Order.CompareTo(b.Order));
            layout.Groups.Add(new PinnedGroupData { Name = string.Empty });

            var occ = new List<bool[]>();
            foreach (var t in tiles)
            {
                var kind = ParseKind(t.Size);
                int w, h;
                SpanOf(kind, out w, out h);

                var placed = false;
                var chosenRow = 0;
                var chosenCol = 0;
                for (var r = 0; !placed; r++)
                {
                    for (var c = 0; c <= TileMetrics.Columns - w; c++)
                    {
                        var free = true;
                        for (var rr = r; rr < r + h && free; rr++)
                        {
                            if (rr >= occ.Count)
                            {
                                continue;
                            }
                            for (var cc = c; cc < c + w; cc++)
                            {
                                if (occ[rr][cc])
                                {
                                    free = false;
                                    break;
                                }
                            }
                        }
                        if (!free)
                        {
                            continue;
                        }

                        while (occ.Count < r + h)
                        {
                            occ.Add(new bool[TileMetrics.Columns]);
                        }
                        for (var rr = r; rr < r + h; rr++)
                        {
                            for (var cc = c; cc < c + w; cc++)
                            {
                                occ[rr][cc] = true;
                            }
                        }
                        chosenRow = r;
                        chosenCol = c;
                        placed = true;
                        break;
                    }
                }

                t.Group = 0;
                t.Col = chosenCol;
                t.Row = chosenRow;
                layout.Tiles.Add(t);
            }
        }

        private static bool IsSmallMap(TileSizeKind kind)
        {
            return kind == TileSizeKind.Small || kind == TileSizeKind.Medium ||
                   kind == TileSizeKind.Wide || kind == TileSizeKind.Large;
        }

        internal static TileSizeKind ParseKind(string size)
        {
            switch ((size ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "small": return TileSizeKind.Small;
                case "wide": return TileSizeKind.Wide;
                case "large": return TileSizeKind.Large;
                case "medium":
                default: return TileSizeKind.Medium;
            }
        }

        internal static void SpanOf(TileSizeKind kind, out int w, out int h)
        {
            switch (kind)
            {
                case TileSizeKind.Small:
                    w = 1;
                    h = 1;
                    break;
                case TileSizeKind.Wide:
                    w = 4;
                    h = 2;
                    break;
                case TileSizeKind.Large:
                    w = 4;
                    h = 4;
                    break;
                case TileSizeKind.Medium:
                default:
                    w = 2;
                    h = 2;
                    break;
            }
        }
    }
}
