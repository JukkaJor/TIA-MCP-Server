using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace TiaOpennessMcp.Tia
{
    /// <summary>
    /// Reads a saved TIA Portal project's System\PEData.plf without TIA Portal and reports WinCC Unified screen
    /// items that have no layer (issue #23). TIA does not show such items on the panel, and selecting one crashes
    /// the screen editor. The file format is not documented; the reader was derived from TIA Portal V21 projects
    /// (and checked on V19 projects with Unified screens):
    /// <list type="bullet">
    /// <item>The file is an append-only log of object records after a 98-byte header. Each record is a 44-byte
    /// header (size, type id, instance id, deletion marker, ..., GUID) and its payload, followed by a 32-byte hash.
    /// The last record of an instance id is its current state; a deleted object ends with a record whose
    /// marker at offset 16 is -1.</item>
    /// <item>A screen (ILScreenData) embeds its 32 layers, each with a GUID.</item>
    /// <item>A screen item (ILScreenItemData) that has a layer contains that layer's GUID as a length-prefixed
    /// string (length byte 0x25, 36 characters).</item>
    /// </list>
    /// </summary>
    public static class HmiLayerScanner
    {
        internal const int FileHeaderSize = 98;
        internal const int RecordHeaderSize = 44;
        internal const int RecordHashSize = 32;
        internal const int ScreenTypeId = 0xCD1002;
        internal const int ScreenItemTypeId = 0xCD1003;
        internal const int FaceplateTypeTypeId = 0xCD1004;
        internal const int ParentRelationId = 0xCD2001;
        internal const int LayerSomTypeId = 0x4E22;
        internal const int LayersPerScreen = 32;

        // Follows the owner/name/type strings at the start of a screen or screen item record.
        private static readonly byte[] NameBlockEnd = { 0x21, 0x20, 0, 0, 0, 0x10, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF };
        // A layer entry in a screen record: "_Guid" 02 03, up to 3 further bytes, int32 0x4E22, the GUID bytes.
        private static readonly byte[] LayerGuidMarker = Encoding.ASCII.GetBytes("_Guid").Concat(new byte[] { 0x02, 0x03 }).ToArray();
        private static readonly byte[] LayerTypeBytes = BitConverter.GetBytes(LayerSomTypeId);
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        public static HmiLayerScanResult Scan(string projectPath, string? screenName = null)
        {
            if (string.IsNullOrWhiteSpace(projectPath))
                throw new ArgumentException("A project path is required.", nameof(projectPath));
            string plfPath = ResolvePeDataPath(projectPath, out string? projectFile);
            var warnings = new List<string>();
            var result = new HmiLayerScanResult { PeDataFile = plfPath, ProjectFile = projectFile ?? "", Warnings = warnings };

            FileReadResult read = ReadFile(plfPath);
            result.LastSavedUtc = read.LastWriteUtc.ToString("o", CultureInfo.InvariantCulture);
            if (read.Problem != null)
            {
                warnings.Add(read.Problem);
                result.Reliable = false;
            }

            var itemsByScreen = read.Items.Values.Where(i => i.ParentId.HasValue && read.Screens.ContainsKey(i.ParentId.Value))
                .GroupBy(i => i.ParentId!.Value).ToDictionary(g => g.Key, g => g.ToList());
            int itemsWithLayer = 0;
            foreach (ScreenRecord screen in read.Screens.Values.OrderBy(s => s.Name ?? "", StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Id))
            {
                List<ItemRecord> items = itemsByScreen.TryGetValue(screen.Id, out List<ItemRecord>? list) ? list : new List<ItemRecord>();
                var report = new HmiLayerScreenReport
                {
                    Name = screen.Name ?? $"(unnamed screen #{screen.Id})",
                    ObjectId = screen.Id,
                    LayerCount = screen.Layers.Count,
                    ItemCount = items.Count
                };
                if (screen.Name == null)
                    warnings.Add($"The name of screen object #{screen.Id} could not be read; it is listed by its object id.");
                bool layersComplete = screen.Layers.Count == LayersPerScreen;
                foreach (ItemRecord item in items.OrderBy(i => i.Id))
                {
                    if (item.LayerReferences.Any(screen.Layers.ContainsKey))
                    {
                        report.ItemsWithLayer++;
                        itemsWithLayer++;
                    }
                    else if (item.LayerReferences.Count > 0 || !layersComplete)
                    {
                        report.UnclassifiedItems++;
                    }
                    else
                    {
                        report.LayerlessItems.Add(new HmiLayerlessItem
                        {
                            Name = item.Name ?? $"(unnamed item #{item.Id})",
                            Type = item.TypeName ?? "",
                            ObjectId = item.Id
                        });
                    }
                }
                if (!layersComplete && items.Count > 0)
                {
                    report.Status = "unknown";
                    warnings.Add($"Screen '{report.Name}' has {screen.Layers.Count} readable layers instead of {LayersPerScreen}; its items were not classified.");
                }
                else if (report.UnclassifiedItems > 0)
                {
                    report.Status = "unknown";
                    warnings.Add($"{report.UnclassifiedItems} item(s) on screen '{report.Name}' reference a layer this check could not find in the screen; they were not classified.");
                }
                else
                {
                    report.Status = report.LayerlessItems.Count > 0 ? "layerless_items" : "ok";
                }
                result.Screens.Add(report);
            }

            foreach (IGrouping<string, HmiLayerScreenReport> duplicate in result.Screens.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                warnings.Add($"{duplicate.Count()} screens are named '{duplicate.Key}' (for example in different HMI devices or groups); tell them apart by ObjectId.");

            int faceplateItems = read.Items.Values.Count(i => i.ParentTypeId == FaceplateTypeTypeId);
            int orphans = read.Items.Values.Count(i => i.ParentTypeId != FaceplateTypeTypeId && !(i.ParentId.HasValue && read.Screens.ContainsKey(i.ParentId.Value)));
            if (!string.IsNullOrWhiteSpace(screenName))
            {
                result.Screens = result.Screens.Where(s => string.Equals(s.Name, screenName, StringComparison.OrdinalIgnoreCase)).ToList();
                if (result.Screens.Count == 0)
                    throw new InvalidOperationException($"Screen '{screenName}' was not found in {plfPath}.");
            }
            else
            {
                result.ItemsNotOnScreen = faceplateItems + orphans;
                if (faceplateItems > 0)
                    warnings.Add($"{faceplateItems} item(s) in faceplate types were not checked.");
                if (orphans > 0)
                {
                    warnings.Add($"{orphans} item(s) have no readable parent screen and were not checked.");
                    result.Reliable = false;
                }
            }

            result.ScreenCount = result.Screens.Count;
            result.ItemCount = result.Screens.Sum(s => s.ItemCount);
            result.LayerlessItemCount = result.Screens.Sum(s => s.LayerlessItems.Count);
            result.ScreensWithLayerlessItems = result.Screens.Count(s => s.Status == "layerless_items");
            foreach (HmiLayerScreenReport screen in result.Screens.Where(s => s.Status == "unknown"))
                screen.LayerlessItems.Clear();
            result.LayerlessItemCount = result.Screens.Sum(s => s.LayerlessItems.Count);
            if (result.Screens.Any(s => s.Status == "unknown"))
                result.Reliable = false;
            string? extension = projectFile == null ? null : Path.GetExtension(projectFile).ToLowerInvariant();
            if (extension != null && extension != ".ap21" && read.Screens.Count > 0)
                warnings.Add($"This check was derived from TIA Portal V21 projects; '{Path.GetFileName(projectFile)}' is from another version. " +
                    "Check the listed items in TIA Portal before repairing.");
            if (read.Items.Count > 0 && itemsWithLayer == 0)
            {
                result.Reliable = false;
                warnings.Add("No screen item in the project references a layer. Either every item was created without a layer, " +
                    "or this TIA Portal version stores layers differently; do not repair on this result alone.");
            }
            return result;
        }

        internal static string ResolvePeDataPath(string projectPath, out string? projectFile)
        {
            projectFile = null;
            string full = Path.GetFullPath(projectPath.Trim().Trim('"', '\''));
            string directory;
            if (Directory.Exists(full))
            {
                directory = full;
            }
            else if (File.Exists(full) && string.Equals(Path.GetFileName(full), "PEData.plf", StringComparison.OrdinalIgnoreCase))
            {
                directory = Path.GetDirectoryName(Path.GetDirectoryName(full)!)!;
            }
            else if (File.Exists(full) && IsProjectExtension(Path.GetExtension(full)))
            {
                directory = Path.GetDirectoryName(full)!;
                projectFile = full;
            }
            else if (File.Exists(full))
            {
                throw new ArgumentException($"'{full}' is not a TIA Portal project file (.apNN), a project directory or PEData.plf.");
            }
            else
            {
                throw new FileNotFoundException($"Project path '{full}' was not found.", full);
            }

            string candidate = Path.Combine(directory, "System", "PEData.plf");
            if (!File.Exists(candidate))
                throw new FileNotFoundException($"'{candidate}' was not found. Pass the project's .apNN file or its directory.", candidate);
            if (projectFile == null && Directory.Exists(directory))
            {
                string[] files = Directory.GetFiles(directory).Where(f => IsProjectExtension(Path.GetExtension(f))).ToArray();
                if (files.Length == 1) projectFile = files[0];
            }
            return candidate;
        }

        private static bool IsProjectExtension(string extension) =>
            extension.Length == 5 && extension.StartsWith(".ap", StringComparison.OrdinalIgnoreCase) &&
            char.IsDigit(extension[3]) && char.IsDigit(extension[4]);

        internal sealed class FileReadResult
        {
            public Dictionary<long, ScreenRecord> Screens { get; } = new Dictionary<long, ScreenRecord>();
            public Dictionary<long, ItemRecord> Items { get; } = new Dictionary<long, ItemRecord>();
            public DateTime LastWriteUtc { get; set; }
            public string? Problem { get; set; }
        }

        // One sequential pass. Only the latest state of each screen and screen item is kept, already reduced to
        // the few facts the check needs.
        internal static FileReadResult ReadFile(string plfPath)
        {
            var result = new FileReadResult();
            var before = new FileInfo(plfPath);
            result.LastWriteUtc = before.LastWriteTimeUtc;
            long lengthBefore = before.Length;
            var header = new byte[RecordHeaderSize];
            FileStream stream;
            try
            {
                stream = new FileStream(plfPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
            }
            catch (IOException error)
            {
                throw new IOException($"'{plfPath}' could not be read ({error.Message}). Check a copy of the project folder instead.", error);
            }

            using (stream)
            {
                long fileLength = stream.Length;
                if (fileLength < FileHeaderSize + RecordHeaderSize)
                    throw new InvalidDataException($"'{plfPath}' is too small to be a TIA Portal PEData file.");
                long offset = FileHeaderSize;
                int records = 0;
                stream.Position = offset;
                while (offset < fileLength)
                {
                    if (offset + RecordHeaderSize > fileLength)
                    {
                        result.Problem = $"PEData.plf ends inside a record header at offset {offset}; later changes are not included.";
                        break;
                    }
                    ReadExactly(stream, header, RecordHeaderSize);
                    int size = BitConverter.ToInt32(header, 0);
                    if (size < RecordHeaderSize || offset + size + RecordHashSize > fileLength)
                    {
                        if (records == 0)
                            throw new InvalidDataException($"'{plfPath}' does not have the PEData record layout this check knows (TIA Portal V21).");
                        result.Problem = $"Reading stopped at an invalid record at offset {offset} of {fileLength}; later changes are not included. " +
                            "Save the project again (or check a copy made while TIA Portal is not saving) and repeat the check.";
                        break;
                    }
                    records++;
                    int typeId = BitConverter.ToInt32(header, 4);
                    long next = offset + size + RecordHashSize;
                    if (typeId == ScreenTypeId || typeId == ScreenItemTypeId)
                    {
                        long id = BitConverter.ToInt64(header, 8);
                        bool deleted = BitConverter.ToInt32(header, 16) == -1;
                        if (deleted)
                        {
                            result.Screens.Remove(id);
                            result.Items.Remove(id);
                        }
                        else
                        {
                            var payload = new byte[size - RecordHeaderSize];
                            ReadExactly(stream, payload, payload.Length);
                            if (typeId == ScreenTypeId)
                            {
                                result.Items.Remove(id);
                                result.Screens[id] = ParseScreen(id, payload);
                            }
                            else
                            {
                                result.Screens.Remove(id);
                                result.Items[id] = ParseItem(id, payload);
                            }
                        }
                    }
                    offset = next;
                    stream.Position = offset;
                }
            }

            var after = new FileInfo(plfPath);
            if (after.LastWriteTimeUtc != result.LastWriteUtc || after.Length != lengthBefore)
                result.Problem = "PEData.plf changed while it was read (TIA Portal may have been saving). Run the check again.";
            return result;
        }

        private static void ReadExactly(Stream stream, byte[] buffer, int count)
        {
            int read = 0;
            while (read < count)
            {
                int n = stream.Read(buffer, read, count - read);
                if (n <= 0) throw new EndOfStreamException("PEData.plf ended inside a record.");
                read += n;
            }
        }

        internal static ScreenRecord ParseScreen(long id, byte[] payload)
        {
            var screen = new ScreenRecord(id) { Name = ReadObjectName(payload, isItem: false, out _) };
            for (int i = IndexOf(payload, LayerGuidMarker, 0); i >= 0; i = IndexOf(payload, LayerGuidMarker, i + 1))
            {
                int typeAt = -1;
                for (int gap = 0; gap <= 3; gap++)
                {
                    int at = i + LayerGuidMarker.Length + gap;
                    if (at + 4 + 16 <= payload.Length && payload[at] == LayerTypeBytes[0] && payload[at + 1] == LayerTypeBytes[1] &&
                        payload[at + 2] == LayerTypeBytes[2] && payload[at + 3] == LayerTypeBytes[3])
                    {
                        typeAt = at;
                        break;
                    }
                }
                if (typeAt < 0) continue;
                var guidBytes = new byte[16];
                Buffer.BlockCopy(payload, typeAt + 4, guidBytes, 0, 16);
                string key = new Guid(guidBytes).ToString("D");
                string name = TryReadString(payload, typeAt + 4 + 16 + 4, out string? layerName, out _) && !string.IsNullOrEmpty(layerName)
                    ? layerName! : "Layer " + screen.Layers.Count.ToString(CultureInfo.InvariantCulture);
                screen.Layers[key] = name;
            }
            return screen;
        }

        internal static ItemRecord ParseItem(long id, byte[] payload)
        {
            var item = new ItemRecord(id) { Name = ReadObjectName(payload, isItem: true, out string? typeName) };
            item.TypeName = typeName;
            byte[] relation = BitConverter.GetBytes(ParentRelationId);
            int at = IndexOf(payload, relation, 0);
            if (at >= 0 && at + 16 <= payload.Length)
            {
                item.ParentTypeId = BitConverter.ToInt32(payload, at + 4);
                item.ParentId = BitConverter.ToInt64(payload, at + 8);
            }
            item.LayerReferences.UnionWith(FindGuidStrings(payload));
            return item;
        }

        // Length-prefixed GUID strings (0x25, then 36 characters in "D" format), lower-cased.
        internal static IEnumerable<string> FindGuidStrings(byte[] payload)
        {
            for (int i = 0; i + 37 <= payload.Length; i++)
            {
                if (payload[i] != 0x25 || !IsGuidText(payload, i + 1)) continue;
                yield return Encoding.ASCII.GetString(payload, i + 1, 36).ToLowerInvariant();
                i += 36;
            }
        }

        private static bool IsGuidText(byte[] data, int start)
        {
            for (int k = 0; k < 36; k++)
            {
                byte c = data[start + k];
                bool dash = k == 8 || k == 13 || k == 18 || k == 23;
                if (dash ? c != (byte)'-' : !((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                    return false;
            }
            return true;
        }

        // The record starts with length-prefixed strings (owner, name and, for items, the type name) that end at
        // NameBlockEnd. Some objects (for example renamed ones) keep the name, and the type name of an item, in a
        // second slot after that block instead.
        internal static string? ReadObjectName(byte[] payload, bool isItem, out string? typeName)
        {
            typeName = null;
            int end = IndexOf(payload, NameBlockEnd, 0, Math.Min(payload.Length, 4096));
            if (end < 0) return null;
            List<string>? strings = null;
            for (int start = Math.Max(0, end - 1024); start < end && strings == null; start++)
                strings = TryReadStringChain(payload, start, end);
            string? name = null;
            if (strings != null)
            {
                var rest = strings.Skip(1).ToList();
                if (isItem && rest.Count > 0 && rest[rest.Count - 1].StartsWith("Hmi", StringComparison.Ordinal))
                {
                    typeName = rest[rest.Count - 1];
                    rest.RemoveAt(rest.Count - 1);
                }
                if (rest.Count > 0 && rest[rest.Count - 1].Length > 0) name = rest[rest.Count - 1];
            }
            // A name in the second slot is the current one (it is written there after a rename).
            int late = end + NameBlockEnd.Length;
            while (late < payload.Length && payload[late] == 0) late++;
            if (late < payload.Length && TryReadString(payload, late, out string? lateName, out int next) && !string.IsNullOrEmpty(lateName))
            {
                name = lateName;
                if (isItem && TryReadString(payload, next, out string? lateType, out _) &&
                    lateType != null && lateType.StartsWith("Hmi", StringComparison.Ordinal))
                    typeName = lateType;
            }
            return name;
        }

        private static List<string>? TryReadStringChain(byte[] payload, int start, int end)
        {
            var strings = new List<string>();
            int position = start;
            while (position < end)
            {
                if (!TryReadString(payload, position, out string? value, out int next) || value == null || next > end)
                    return null;
                strings.Add(value);
                position = next;
            }
            return position == end && strings.Count >= 1 && strings.Count <= 4 && strings[0].Length > 0 ? strings : null;
        }

        // A string is a 7-bit encoded length (UTF-8 byte count + 1; 0 is null) followed by UTF-8 bytes.
        internal static bool TryReadString(byte[] payload, int position, out string? value, out int next)
        {
            value = null;
            next = position;
            int length = 0, shift = 0;
            while (true)
            {
                if (next >= payload.Length || shift > 28) return false;
                byte b = payload[next++];
                length |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
            }
            if (length == 0) return false;
            int count = length - 1;
            if (count < 0 || count > 4096 || next + count > payload.Length) return false;
            for (int i = next; i < next + count; i++)
                if (payload[i] < 0x20 || payload[i] == 0x7F) return false;
            try
            {
                value = StrictUtf8.GetString(payload, next, count);
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
            next += count;
            return true;
        }

        internal static int IndexOf(byte[] data, byte[] pattern, int start, int limit = -1)
        {
            int last = (limit < 0 ? data.Length : Math.Min(limit, data.Length)) - pattern.Length;
            for (int i = Math.Max(0, start); i <= last; i++)
            {
                int j = 0;
                while (j < pattern.Length && data[i + j] == pattern[j]) j++;
                if (j == pattern.Length) return i;
            }
            return -1;
        }

        internal sealed class ScreenRecord
        {
            public ScreenRecord(long id) { Id = id; }
            public long Id { get; }
            public string? Name { get; set; }
            public Dictionary<string, string> Layers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        internal sealed class ItemRecord
        {
            public ItemRecord(long id) { Id = id; }
            public long Id { get; }
            public string? Name { get; set; }
            public string? TypeName { get; set; }
            public long? ParentId { get; set; }
            public int ParentTypeId { get; set; }
            public HashSet<string> LayerReferences { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public sealed class HmiLayerScanResult
    {
        public string PeDataFile { get; set; } = "";
        public string ProjectFile { get; set; } = "";
        public string LastSavedUtc { get; set; } = "";
        public bool Reliable { get; set; } = true;
        public int ScreenCount { get; set; }
        public int ItemCount { get; set; }
        public int LayerlessItemCount { get; set; }
        public int ScreensWithLayerlessItems { get; set; }
        public int ItemsNotOnScreen { get; set; }
        public List<HmiLayerScreenReport> Screens { get; set; } = new List<HmiLayerScreenReport>();
        public List<string> Warnings { get; set; } = new List<string>();
        public string? Note { get; set; }
    }

    public sealed class HmiLayerScreenReport
    {
        public string Name { get; set; } = "";
        public long ObjectId { get; set; }
        public string Status { get; set; } = "ok";
        public int ItemCount { get; set; }
        public int ItemsWithLayer { get; set; }
        public int UnclassifiedItems { get; set; }
        public int LayerCount { get; set; }
        public List<HmiLayerlessItem> LayerlessItems { get; set; } = new List<HmiLayerlessItem>();
    }

    public sealed class HmiLayerlessItem
    {
        public string Name { get; set; } = "";
        public string Type { get; set; } = "";
        public long ObjectId { get; set; }
    }
}
