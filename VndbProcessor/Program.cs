using System;
using System.Collections.Generic;
using System.IO;
using System.Formats.Tar;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ZstdSharp;
using System.Security.Cryptography;
using System.Threading;
using System.Collections.Concurrent;

internal class Program
{
    private const string DownloadUrl = "https://dl.vndb.org/dump/vndb-db-latest.tar.zst";
    private const string DownloadFileName = "vndb-db-latest.tar.zst";
    private const string TempDir = "temp";
    private const string DbDirName = "db";
    private const string ReleasesOutputDir = "releases";
    private const string DateOutputDir = "vn_by_date";
    private const string DevOutputDir = "vn_by_developer";
    private const string VidOutputDir = "vn_by_vid";

    private static readonly object ConsoleLock = new();

    // ===================== 新增：概览内存模型 =====================
    private record ProducerOverview(string Id, string Name, string Alias, string Type, string Description);
    private record VnOverview(string Id, string Name, string Alias);

    // 预构建的 Producer/VN 目录信息（避免重复计算）
    private class ProducerInfo
    {
        public string Id = "";
        public string Name = "";
        public string SanitizedName = "";
        public string DirFullPath = "";
        public string Alias = "";
        public string Type = "";
        public string Description = "";
    }

    private class VnInfo
    {
        public string Id = "";
        public string Name = "";
        public string SanitizedDirName = "";
        public string DirFullPath = "";
        public string Alias = "";
    }

    private static async Task Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        LogSection("VNDB Dump 处理程序开始");

        await EnsureDownloadAsync();
        await ExtractAllAsync();

        LogSection("解析数据表");
        var loader = new TableLoader(Path.Combine(TempDir, DbDirName));
        var releasesTable = loader.Load("releases");
        var releaseTitlesTable = loader.Load("releases_titles");
        var releaseVnTable = loader.Load("releases_vn");
        var vnTable = loader.Load("vn");
        var vnTitlesTable = loader.Load("vn_titles");
        var releasesProducers = loader.Load("releases_producers");
        var producersTable = loader.Load("producers");
        LogInfo("数据表加载完毕");

        var producers = producersTable.Rows.Select(r => new Producer(r)).ToDictionary(p => p.Id, p => p);
        var vnMap = vnTable.Rows.Select(r => new VN(r)).ToDictionary(v => v.Id, v => v);

        var vnTitlesLookup = vnTitlesTable.Rows
            .GroupBy(r => r["id"])
            .ToDictionary(g => g.Key, g => g.Select(r => new VnTitle(r)).ToList());

        var releaseTitleLookup = releaseTitlesTable.Rows
            .GroupBy(r => r["id"])
            .ToDictionary(g => g.Key, g => g.Select(r => new ReleaseTitle(r)).ToList());

        var releaseVnLookup = releaseVnTable.Rows
            .GroupBy(r => r["id"])
            .ToDictionary(g => g.Key, g => g.Select(r => new ReleaseVnLink(r)).ToList());

        var releases = releasesTable.Rows.Select(r => new Release(r)).ToList();

        var releaseProducerLinks = releasesProducers.Rows
            .GroupBy(r => r["id"])
            .ToDictionary(g => g.Key, g => g.Select(r => new ReleaseProducerLink(r)).ToList());

        Directory.CreateDirectory(ReleasesOutputDir);
        Directory.CreateDirectory(DateOutputDir);
        Directory.CreateDirectory(DevOutputDir);
        Directory.CreateDirectory(VidOutputDir);

        LogSection("预构建概览信息（内存）");

        // 构建所有 Producer 概览 & 其目录信息（即使没有 Release 也保留）
        var producerInfoMap = new ConcurrentDictionary<string, ProducerInfo>();
        foreach (var prod in producers.Values)
        {
            var aliasField = BuildAliasField(prod);
            var info = new ProducerInfo
            {
                Id = prod.Id,
                Name = prod.Name,
                SanitizedName = SanitizeFileName(prod.Name),
                Alias = aliasField,
                Type = prod.Type,
                Description = prod.Description
            };
            // 目录延迟创建（仅在有 Release 时创建）
            info.DirFullPath = Path.Combine(
                DevOutputDir,
                BucketRange(prod.Id, 10000),
                BucketRange(prod.Id, 1000),
                BucketRange(prod.Id, 200),
                $"{prod.Id}_{info.SanitizedName}");
            producerInfoMap[prod.Id] = info;
        }

        // 构建所有 VN 概览 & 其目录信息
        var vnInfoMap = new ConcurrentDictionary<string, VnInfo>();
        foreach (var vn in vnMap.Values)
        {
            string name = ResolveOriginalVnTitle(vn, vnTitlesLookup);
            if (string.IsNullOrWhiteSpace(name)) name = vn.Id;

            string alias = "";
            if (vnTitlesLookup.TryGetValue(vn.Id, out var titles))
            {
                var distinct = titles
                    .Select(t => t.Title)
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Distinct()
                    .ToList();
                alias = string.Join("\n", distinct.Where(t => t != name));
            }

            var dirName = $"{vn.Id}_{SanitizeFileName(name)}";
            var info = new VnInfo
            {
                Id = vn.Id,
                Name = name,
                SanitizedDirName = dirName,
                Alias = alias
            };
            info.DirFullPath = Path.Combine(
                VidOutputDir,
                BucketRange(vn.Id, 10000),
                BucketRange(vn.Id, 1000),
                BucketRange(vn.Id, 200),
                info.SanitizedDirName);
            vnInfoMap[vn.Id] = info;
        }

        LogInfo($"Producer 概览条目: {producerInfoMap.Count}, VN 概览条目: {vnInfoMap.Count}");

        LogSection("生成Info文件");
        ProcessReleasesUnified(
            releases,
            releaseVnLookup,
            vnMap,
            releaseTitleLookup,
            vnTitlesLookup,
            releaseProducerLinks,
            producers,
            producerInfoMap,
            vnInfoMap);

        LogSection("生成概览文件");
        WriteOverviews(producerInfoMap, vnInfoMap);

        LogSection("全部完成");
    }

    // ===================== 新增：统一处理 =====================
    private static void ProcessReleasesUnified(
        List<Release> releases,
        Dictionary<string, List<ReleaseVnLink>> releaseVnLookup,
        Dictionary<string, VN> vnMap,
        Dictionary<string, List<ReleaseTitle>> releaseTitleLookup,
        Dictionary<string, List<VnTitle>> vnTitlesLookup,
        Dictionary<string, List<ReleaseProducerLink>> releaseProducerLinks,
        Dictionary<string, Producer> producers,
        ConcurrentDictionary<string, ProducerInfo> producerInfoMap,
        ConcurrentDictionary<string, VnInfo> vnInfoMap)
    {
        var progress = new ProgressBar("生成并分类", releases.Count);
        var po = new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount };

        Parallel.ForEach(releases, po, rel =>
        {
            try
            {
                string? releaseVNIDs = null;
                // 1. 构建VN列表
                if (releaseVnLookup.TryGetValue(rel.Id, out var vnLinksForRelease))
                {
                    releaseVNIDs = string.Join(",", vnLinksForRelease.Select(vnl => vnl.Vid));
                }

                // 2. 解析发布标题
                string releaseTitle = ResolveReleaseTitle(rel, releaseTitleLookup);

                // 3. 选择一个开发者（与旧逻辑相同：优先 developer=true，再 fallback publisher）
                string developerName = "UnknownDeveloper";
                string descriptionEscaped = "";
                if (releaseProducerLinks.TryGetValue(rel.Id, out var prodLinks))
                {
                    var devCandidates = prodLinks
                        .Where(l => l.IsDeveloper && producers.ContainsKey(l.Pid))
                        .Select(l => producers[l.Pid])
                        .ToList();
                    if (devCandidates.Count == 0)
                    {
                        devCandidates = [.. prodLinks
                            .Where(l => l.IsPublisher && producers.ContainsKey(l.Pid))
                            .Select(l => producers[l.Pid])];
                    }
                    if (devCandidates.Count > 0)
                    {
                        developerName = string.Join('&', devCandidates.Select(p => p.Name));
                        descriptionEscaped = EscapeMultiline(string.Join("\r\n\r\n", devCandidates.Select(p => string.IsNullOrWhiteSpace(p.Description) ? "" : $"{p.Name}:{p.Description}")));

                        string tmp = descriptionEscaped;
                        do
                        {
                            descriptionEscaped = tmp;
                            tmp = descriptionEscaped.Replace("\r\n\r\n\r\n", "\r\n\r\n");
                        }
                        while (tmp != descriptionEscaped);
                    }
                }

                // 4. 生成文件名并落盘主文件
                string dateTag = BuildDateTag(rel.Released);
                string safeDev = SanitizeFileName(developerName);
                string safeTitle = SanitizeFileName(releaseTitle);
                string rawFileName = $"{dateTag}[{safeDev}] {safeTitle}.{releaseVNIDs ?? "no_vid"}.{rel.Id}.info.txt";
                string finalFileName = EnsureFileNameLength(ReleasesOutputDir, rawFileName);
                string mainPath = Path.Combine(ReleasesOutputDir, finalFileName);
                string extendedPath = ToExtendedPath(mainPath);

                var sb = new StringBuilder();
                sb.AppendLine($"vnid:{releaseVNIDs ?? ""}");
                sb.AppendLine($"release_id:{rel.Id}");
                sb.AppendLine($"developer:{safeDev}");

                if (releaseProducerLinks.TryGetValue(rel.Id, out var allProdLinks))
                {
                    var publishers = allProdLinks
                        .Where(l => producers.ContainsKey(l.Pid))
                        .Select(l => producers[l.Pid])
                        .ToList();
                    sb.AppendLine($"publisher:{string.Join('&', publishers.Select(p => p.Name))}");
                }
                if (!string.IsNullOrWhiteSpace(descriptionEscaped))
                {
                    sb.AppendLine($"dev description:{descriptionEscaped}");
                }

                if (releaseVNIDs != null)
                {
                    foreach (var vnStr in releaseVNIDs.Split(','))
                    {
                        if (vnMap.TryGetValue(vnStr, out var vn) && vn is not null)
                        {
                            sb.AppendLine();
                            sb.AppendLine($"{vn.Id}");
                            string? vnOrigName = null;
                            HashSet<string> vnAlias = [..vn.Alias.Split("\\n")];
                            if (vnTitlesLookup.TryGetValue(vn.Id, out var titles))
                            {
                                foreach(var title in titles)
                                {
                                    if (vnOrigName == null && title.Official && title.Lang == vn.Olang)
                                    {
                                        vnOrigName = title.Title;
                                    }
                                    else
                                    {
                                        vnAlias.Add(title.Title);
                                    }
                                    if (!string.IsNullOrWhiteSpace(title.Latin))
                                    {
                                        vnAlias.Add(title.Latin);
                                    }
                                }
                                if (vnOrigName != null)
                                {
                                    sb.AppendLine($"Original Name:{vnOrigName}");
                                }
                                vnAlias.RemoveWhere((a) => string.IsNullOrWhiteSpace(a));
                                if (vnAlias.Count > 0)
                                {
                                    sb.AppendLine($"Alias:{string.Join('|', vnAlias)}");
                                }
                            }
                            if (!string.IsNullOrWhiteSpace(vn.Description))
                            {
                                sb.AppendLine($"Description:{EscapeMultiline(vn.Description)}");
                            }
                        }
                    }
                }

                File.WriteAllText(extendedPath, sb.ToString(), Encoding.UTF8);

                // 5. 日期分类复制
                {
                    DateInfo di = ExtractDateInfo(rel, vnMap, releaseVnLookup);
                    string targetDir;
                    if (!di.IsKnown)
                    {
                        targetDir = Path.Combine(DateOutputDir, "Unknown");
                    }
                    else
                    {
                        string decadeFolder = GetDecadeFolder(di.Year);
                        string yearFolder = di.Year.ToString();
                        string monthFolder = di.Month.HasValue ? di.Month.Value.ToString("00") : "00";
                        targetDir = Path.Combine(DateOutputDir, decadeFolder, yearFolder, monthFolder);
                    }
                    Directory.CreateDirectory(targetDir);
                    string dest = Path.Combine(targetDir, Path.GetFileName(mainPath));
                    TryCopyFileIfNotExists(mainPath, dest);
                }

                // 6. 开发者分类复制（关联的所有 producer，不止主 developer）
                if (releaseProducerLinks.TryGetValue(rel.Id, out var releaseProds))
                {
                    foreach (var link in releaseProds)
                    {
                        if (!producerInfoMap.TryGetValue(link.Pid, out var pinfo))
                            continue; // 理论上不会
                        // 仅在复制时创建目录
                        Directory.CreateDirectory(pinfo.DirFullPath);
                        string dest = Path.Combine(pinfo.DirFullPath, Path.GetFileName(mainPath));
                        TryCopyFileIfNotExists(mainPath, dest);
                    }
                }

                // 7. VN 分类复制（此 Release 的全部关联 VN）
                if (releaseVnLookup.TryGetValue(rel.Id, out var vnLinks))
                {
                    foreach (var l in vnLinks)
                    {
                        if (!vnInfoMap.TryGetValue(l.Vid, out var vinfo))
                            continue;
                        Directory.CreateDirectory(vinfo.DirFullPath);
                        string dest = Path.Combine(vinfo.DirFullPath, Path.GetFileName(mainPath));
                        TryCopyFileIfNotExists(mainPath, dest);
                    }
                }
            }
            catch (Exception ex)
            {
                LogWarn($"处理 Release 失败 rid={rel.Id}: {ex.Message}");
            }
            finally
            {
                progress.Increment();
            }
        });

        progress.Finish();
    }

    // ===================== 新增：一次性写出概览 =====================
    private static void WriteOverviews(
        ConcurrentDictionary<string, ProducerInfo> producerInfoMap,
        ConcurrentDictionary<string, VnInfo> vnInfoMap)
    {
        // 写开发者概览
        {
            string overviewPath = Path.Combine(DevOutputDir, "overview.csv");
            Directory.CreateDirectory(DevOutputDir);
            var list = producerInfoMap.Values.ToList();
            list.Sort((a, b) => ExtractNumeric(a.Id).CompareTo(ExtractNumeric(b.Id)));
            using var sw = new StreamWriter(overviewPath, false, Encoding.UTF8);
            sw.WriteLine("ID,名称,别名,类型,备注");
            foreach (var p in list)
            {
                sw.WriteLine($"{EscapeCsv(p.Id)},{EscapeCsv(p.Name)},{EscapeCsv(p.Alias)},{EscapeCsv(p.Type)},{EscapeCsv(p.Description)}");
            }
        }

        // 写 VN 概览
        {
            string overviewPath = Path.Combine(VidOutputDir, "overview.csv");
            Directory.CreateDirectory(VidOutputDir);
            var list = vnInfoMap.Values.ToList();
            list.Sort((a, b) => ExtractNumeric(a.Id).CompareTo(ExtractNumeric(b.Id)));
            using var sw = new StreamWriter(overviewPath, false, Encoding.UTF8);
            sw.WriteLine("ID,名称,别名");
            foreach (var v in list)
            {
                sw.WriteLine($"{EscapeCsv(v.Id)},{EscapeCsv(v.Name)},{EscapeCsv(v.Alias)}");
            }
        }

        LogInfo("概览文件写出完成");
    }

    private static int ExtractNumeric(string id)
    {
        var m = Regex.Match(id, @"\D*(\d+)");
        if (m.Success && int.TryParse(m.Groups[1].Value, out int num))
            return num;
        return int.MaxValue;
    }

    // ===================== 进度条辅助（保留） =====================
    private class ProgressBar
    {
        private readonly string _label;
        private readonly int _total;
        private readonly int _barWidth;
        private int _current;
        private DateTime _lastDraw = DateTime.UtcNow;
        private readonly int _minIntervalMs;

        public ProgressBar(string label, int total, int barWidth = 40, int minIntervalMs = 120)
        {
            _label = label;
            _total = total < 0 ? 0 : total;
            _barWidth = barWidth;
            _minIntervalMs = minIntervalMs;
            _current = 0;
            Draw(0);
        }

        public void Increment(int step = 1) => Add(step);

        public void Add(int step)
        {
            int val = Interlocked.Add(ref _current, step);
            if (ShouldDraw(val))
                Draw(val);
        }

        public void Finish()
        {
            Draw(_total);
            lock (ConsoleLock) Console.WriteLine();
        }

        private bool ShouldDraw(int val)
        {
            if (val >= _total) return true;
            var now = DateTime.UtcNow;
            if ((now - _lastDraw).TotalMilliseconds >= _minIntervalMs)
            {
                _lastDraw = now;
                return true;
            }
            return false;
        }

        private void Draw(int current)
        {
            double pct = _total == 0 ? 100 : (double)current / _total * 100.0;
            if (pct > 100) pct = 100;
            int filled = _total == 0 ? _barWidth : (int)(pct / 100 * _barWidth);
            if (filled > _barWidth) filled = _barWidth;
            string bar = new string('#', filled) + new string('-', _barWidth - filled);
            lock (ConsoleLock)
            {
                Console.Write($"\r{_label} [{bar}] {pct,6:F2}% ({current}/{_total})");
            }
        }
    }

    private static void TryCopyFileIfNotExists(string src, string dest)
    {
        try
        {
            if (File.Exists(dest)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(src, dest, false);
        }
        catch (IOException)
        {
        }
        catch (Exception ex)
        {
            LogWarn($"复制失败: {src} -> {dest} : {ex.Message}");
        }
    }

    // ===================== 通用与原逻辑保留部分 =====================
    private static string ShortHash(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        var sb = new StringBuilder(8);
        for (int i = 0; i < 4; i++)
            sb.Append(bytes[i].ToString("x2"));
        return sb.ToString();
    }

    private static string EnsureFileNameLength(string directory, string fileName, int maxTotalLength = 240)
    {
        string full = Path.Combine(directory, fileName);
        if (full.Length <= maxTotalLength) return fileName;

        var tailMatch = Regex.Match(fileName, @"(\.v\d+\.r\d+\.info\.txt)$", RegexOptions.IgnoreCase);
        string tail = tailMatch.Success ? tailMatch.Groups[1].Value : Path.GetExtension(fileName);
        string head = tailMatch.Success
            ? fileName[..^tail.Length]
            : Path.GetFileNameWithoutExtension(fileName);

        string hash = ShortHash(head);
        int allowedForHead = maxTotalLength - directory.Length - 1 - tail.Length - hash.Length - 1;
        if (allowedForHead < 10) allowedForHead = 10;

        string truncatedHead = head.Length > allowedForHead
            ? head[..allowedForHead]
            : head;

        string newFileName = $"{truncatedHead}~{hash}{tail}";
        if (Path.Combine(directory, newFileName).Length > maxTotalLength)
        {
            return EnsureFileNameLength(directory, newFileName, maxTotalLength);
        }
        return newFileName;
    }

    private static string ToExtendedPath(string path)
    {
        string full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\")) return full;
        if (full.StartsWith(@"\\"))
            return @"\\?\UNC\" + full[2..];
        return @"\\?\" + full;
    }

    private static async Task EnsureDownloadAsync()
    {
        LogSection("检查/下载压缩包");

        if (File.Exists(DownloadFileName))
        {
            var age = DateTime.UtcNow - File.GetCreationTimeUtc(DownloadFileName);
            if (age < TimeSpan.FromHours(24))
            {
                LogInfo($"已有 {DownloadFileName} 且未超过 24 小时（{age.TotalHours:F1}h），跳过下载。");
                return;
            }
            else
            {
                LogInfo("文件存在但已过期，将重新下载。");
            }
        }

        using var http = new HttpClient();
        using var response = await http.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength ?? -1L;
        long read = 0;
        byte[] buffer = new byte[81920];

        using var input = await response.Content.ReadAsStreamAsync();
        using var output = File.Create(DownloadFileName);

        DateTime lastUpdate = DateTime.UtcNow;
        while (true)
        {
            int n = await input.ReadAsync(buffer, 0, buffer.Length);
            if (n == 0) break;
            await output.WriteAsync(buffer.AsMemory(0, n));
            read += n;

            if ((DateTime.UtcNow - lastUpdate).TotalMilliseconds > 200)
            {
                if (total > 0)
                {
                    double pct = read * 100.0 / total;
                    RenderInlineProgress("下载", pct, read, total);
                }
                else
                {
                    RenderInlineProgress("下载", -1, read, total);
                }
                lastUpdate = DateTime.UtcNow;
            }
        }
        RenderInlineProgress("下载", 100, total, total, true);
        Console.WriteLine();
        LogInfo("下载完成");
    }

    private static async Task ExtractAllAsync()
    {
        LogSection("解压 zst & tar");

        if (Directory.Exists(TempDir))
            Directory.Delete(TempDir, true);
        Directory.CreateDirectory(TempDir);

        string zstPath = DownloadFileName;
        if (!File.Exists(zstPath))
        {
            LogError("未找到下载文件，无法解压。");
            return;
        }

        using var inFile = File.OpenRead(zstPath);
        using var zstdStream = new DecompressionStream(inFile);
        var reader = new TarReader(zstdStream);

        int count = 0;
        TarEntry? entry;
        while ((entry = reader.GetNextEntry()) != null)
        {
            count++;
            string fullPath = Path.Combine(TempDir, entry.Name.Replace('/', Path.DirectorySeparatorChar));

            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(fullPath);
                    break;
                case TarEntryType.RegularFile:
                case TarEntryType.V7RegularFile:
                    Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                    using (var fs = File.Create(fullPath))
                        entry.DataStream?.CopyTo(fs);
                    break;
                default:
                    break;
            }
            if (count % 50 == 0)
                RenderInlineProgress("解压", -1, count, -1);
        }
        RenderInlineProgress("解压", 100, count, count, true);
        Console.WriteLine();
        LogInfo("解压完成");
        await Task.CompletedTask;
    }

    private class TableLoader(string root)
    {
        private readonly string _root = root;
        public Table Load(string baseName)
        {
            string headerPath = Path.Combine(_root, baseName + ".header");
            string dataPath = Path.Combine(_root, baseName);
            if (!File.Exists(headerPath))
                throw new FileNotFoundException("缺少 header 文件: " + headerPath);
            if (!File.Exists(dataPath))
                throw new FileNotFoundException("缺少数据文件: " + dataPath);

            var header = File.ReadAllText(headerPath, Encoding.UTF8).TrimEnd('\r', '\n');
            var columns = header.Split('\t');

            var rows = new List<Row>();
            foreach (var line in File.ReadLines(dataPath, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var parts = line.Split('\t');
                if (parts.Length != columns.Length)
                {
                    LogWarn($"列数不匹配: {baseName} 行: {line}");
                    continue;
                }
                var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < columns.Length; i++)
                {
                    var val = parts[i];
                    if (val == "\\N") val = "";
                    dict[columns[i]] = val;
                }
                rows.Add(new Row(dict));
            }
            return new Table(baseName, [.. columns], rows);
        }
    }

    private record Row(Dictionary<string, string> Data)
    {
        public string this[string key] => Data.TryGetValue(key, out var v) ? v : "";
    }

    private record Table(string Name, List<string> Columns, List<Row> Rows);

    private static bool ParseBool(string v) =>
        v == "1" || v.Equals("t", StringComparison.OrdinalIgnoreCase);

    private class Release(Row r)
    {
        public string Id { get; } = r["id"];
        public string ReleasedRaw { get; } = r["released"];
        public string Released => ReleasedRaw;
    }

    private class ReleaseTitle(Row r)
    {
        public string Id { get; } = r["id"];
        public string Lang { get; } = r["lang"];
        public bool Mtl { get; } = ParseBool(r["mtl"]);
        public string Title { get; } = r["title"];
        public string Latin { get; } = r["latin"];
    }

    private class ReleaseVnLink(Row r)
    {
        public string Id { get; } = r["id"];
        public string Vid { get; } = r["vid"];
        public string RType { get; } = r["rtype"];
    }

    private class VN(Row r)
    {
        public string Id { get; } = r["id"];
        public string Olang { get; } = r["olang"];
        public string Alias { get; } = r["alias"];
        public string Description { get; } = r["description"];
    }

    private class VnTitle(Row r)
    {
        public string Id { get; } = r["id"];
        public string Lang { get; } = r["lang"];
        public bool Official { get; } = ParseBool(r["official"]);
        public string Title { get; } = r["title"];
        public string Latin { get; } = r["latin"];
    }

    private class ReleaseProducerLink(Row r)
    {
        public string Id { get; } = r["id"];
        public string Pid { get; } = r["pid"];
        public bool IsDeveloper { get; } = ParseBool(r["developer"]);
        public bool IsPublisher { get; } = ParseBool(r["publisher"]);
    }

    private class Producer(Row r)
    {
        public string Id { get; } = r["id"];
        public string Type { get; } = r["type"];
        public string Lang { get; } = r["lang"];
        public string Name { get; } = r["name"];
        public string Latin { get; } = r["latin"];
        public string AliasRaw { get; } = r["alias"];
        public string Description { get; } = r["description"];
        public string NameSanitized => SanitizeFileName(Name);

        public IEnumerable<string> GetAliases()
        {
            var list = new List<string>();
            if (!string.IsNullOrWhiteSpace(AliasRaw))
            {
                foreach (var part in AliasRaw.Split("\\n", StringSplitOptions.RemoveEmptyEntries))
                {
                    var p = part.Trim();
                    if (p.Length > 0) list.Add(p);
                }
            }
            if (!string.IsNullOrWhiteSpace(Latin) && !list.Contains(Latin))
                list.Add(Latin);
            return list;
        }
    }

    private static string ResolveReleaseTitle(Release rel, Dictionary<string, List<ReleaseTitle>> releaseTitleLookup)
    {
        if (releaseTitleLookup.TryGetValue(rel.Id, out var list))
        {
            var chosen = list
                .OrderByDescending(r => !r.Mtl)
                .ThenBy(r => r.Lang != "ja")
                .FirstOrDefault();
            if (chosen != null && !string.IsNullOrWhiteSpace(chosen.Title))
                return chosen.Title;
        }
        return "";
    }

    private static string ResolveOriginalVnTitle(VN vn, Dictionary<string, List<VnTitle>> vnTitlesLookup)
    {
        if (vnTitlesLookup.TryGetValue(vn.Id, out var list))
        {
            var chosen = list
                .OrderByDescending(vt => vt.Lang == vn.Olang)
                .ThenByDescending(vt => vt.Official)
                .FirstOrDefault();
            if (chosen != null && !string.IsNullOrWhiteSpace(chosen.Title))
                return chosen.Title;
        }
        return "";
    }

    private static string BuildDateTag(string? releasedRaw)
    {
        if (string.IsNullOrWhiteSpace(releasedRaw)) return "[TBA]";
        releasedRaw = releasedRaw.Trim();
        if (releasedRaw == "99999999") return "[TBA]";
        if (releasedRaw.Length != 8 || !releasedRaw.All(char.IsDigit)) return "[TBA]";

        string yyyy = releasedRaw[..4];
        string mm = releasedRaw.Substring(4, 2);
        string dd = releasedRaw.Substring(6, 2);
        string yy = yyyy[2..];

        bool monthUnknown = mm == "99";
        bool dayUnknown = dd == "99";

        if (monthUnknown && dayUnknown) return $"[{yy}XXXX]";
        if (!monthUnknown && dayUnknown) return $"[{yy}{mm}XX]";
        if (!monthUnknown && !dayUnknown) return $"[{yy}{mm}{dd}]";
        return $"[{yy}XXXX]";
    }

    private static string BuildAliasField(Producer p)
    {
        var aliasList = p.GetAliases().Distinct().ToList();
        if (aliasList.Count == 0) return "";
        return string.Join("\n", aliasList);
    }

    private static string EscapeMultiline(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '\r': break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }

    private record DateInfo(bool IsKnown, int Year, int? Month, int? Day);

    private static DateInfo ExtractDateInfo(
        Release rel,
        Dictionary<string, VN> vnMap,
        Dictionary<string, List<ReleaseVnLink>> releaseVnLookup)
    {
        string? raw = rel.Released;
        if (string.IsNullOrWhiteSpace(raw) || raw == "99999999") return new DateInfo(false, 0, null, null);
        if (raw.Length != 8 || !raw.All(char.IsDigit)) return new DateInfo(false, 0, null, null);

        string yyyy = raw[..4];
        string mm = raw.Substring(4, 2);
        string dd = raw.Substring(6, 2);

        if (!int.TryParse(yyyy, out int year)) return new DateInfo(false, 0, null, null);
        int? month = null;
        int? day = null;
        if (mm != "99" && int.TryParse(mm, out int m) && m is >= 1 and <= 12) month = m;
        if (dd != "99" && int.TryParse(dd, out int d) && d is >= 1 and <= 31) day = d;
        return new DateInfo(true, year, month, day);
    }

    private static string GetDecadeFolder(int year)
    {
        int start = year / 10 * 10;
        if (start == year) start -= 9;
        else start++;
        return $"{start}-{start + 9}";
    }

    private static readonly Dictionary<char, char> FullWidthMap = new()
    {
        { '/', '／' }, { '\\', '＼' }, { ':', '：' }, { '*', '＊' },
        { '?', '？' }, { '"', '＂' }, { '<', '＜' }, { '>', '＞' }, { '|', '｜' }
    };

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "_";
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (invalid.Contains(ch))
            {
                if (FullWidthMap.TryGetValue(ch, out var fw))
                    sb.Append(fw);
                else if (ch < 32)
                    sb.Append('_');
                else
                    sb.Append('_');
            }
            else sb.Append(ch);
        }
        var result = sb.ToString().Trim();
        if (result.Length == 0) result = "_";
        return result;
    }

    private static string BucketRange(string idWithPrefix, int span)
    {
        var m = Regex.Match(idWithPrefix, @"\D+(\d+)");
        if (!m.Success) return "0-" + span;
        if (!int.TryParse(m.Groups[1].Value, out int num)) return "0-" + span;
        if (num <= 0) num = 1;
        int start = ((num - 1) / span) * span + 1;
        int end = start + span - 1;
        return $"{start.ToString().PadLeft(5, '0')}-{end.ToString().PadLeft(5, '0')}";
    }

    private static string EscapeCsv(string v)
    {
        if (v == null) return "";
        bool needQuote = v.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0;
        string s = v.Replace("\"", "\"\"");
        return needQuote ? $"\"{s}\"" : s;
    }

    private static void RenderInlineProgress(string label, double pct, long current, long total, bool end = false)
    {
        const int barWidth = 40;
        string bar;
        if (pct < 0)
        {
            bar = new string('.', barWidth);
            lock (ConsoleLock)
            {
                Console.Write($"\r{label} [{bar}] ??% ({current}/{(total < 0 ? 0 : total)})  ");
                if (end) Console.WriteLine();
            }
            return;
        }
        if (pct > 100) pct = 100;
        int filled = (int)(pct / 100 * barWidth);
        if (filled > barWidth) filled = barWidth;
        bar = new string('#', filled) + new string('-', barWidth - filled);
        lock (ConsoleLock)
        {
            Console.Write($"\r{label} [{bar}] {pct,6:F2}% ({current}/{(total < 0 ? current : total)})");
            if (end) Console.WriteLine();
        }
    }

    private static void LogSection(string msg)
    {
        lock (ConsoleLock)
        {
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine($"\n=== {msg} ===");
            Console.ResetColor();
        }
    }
    private static void LogInfo(string msg)
    {
        lock (ConsoleLock)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"[INFO] {msg}");
            Console.ResetColor();
        }
    }
    private static void LogWarn(string msg)
    {
        lock (ConsoleLock)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"[WARN] {msg}");
            Console.ResetColor();
        }
    }
    private static void LogError(string msg)
    {
        lock (ConsoleLock)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[ERROR] {msg}");
            Console.ResetColor();
        }
    }
}