using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace Roseu7.ImportGuard
{
    /// <summary>保留した1回分の解析。別スレッドで進め、ファイルごとの結果は次から使い回せるよう保存する</summary>
    sealed class Inspection
    {
        public List<CodeFinding> Findings = new List<CodeFinding>();
        /// <summary>読み取れなかった範囲</summary>
        public List<string> Unread = new List<string>();
        /// <summary>元のパス → 調べた中身のキー</summary>
        Dictionary<string, string> keys = new Dictionary<string, string>();

        public IEnumerable<CodeFinding> Attention => Findings.Where(f => f.Attention);

        static readonly CancellationTokenSource Reloading = new CancellationTokenSource();
        static readonly SemaphoreSlim Slots = new SemaphoreSlim(4);
        internal const int MaxFiles = 10000;
        internal const long MaxBatchBytes = 512L * 1024 * 1024;

        [InitializeOnLoadMethod]
        static void StopBeforeReload() => AssemblyReloadEvents.beforeAssemblyReload += Reloading.Cancel;

        /// <param name="again">保存済みの結果を使わずに調べ直す</param>
        public static Task<Inspection> Start(ImportGuard.Batch batch, bool again)
        {
            var files = batch.Files.Take(MaxFiles).Select(rel => (Rel: rel, Path: batch.StoredPath(rel))).ToList();
            var truncated = batch.Files.Count > MaxFiles;
            var limit = InspectionCache.LimitBytes; // EditorPrefsはメインスレッドでしか読めない
            return Task.Run(() =>
            {
                var results = new ConcurrentDictionary<string, (string Key, FileReport Report)>();
                long remainingBytes = MaxBatchBytes;
                long remainingEntries = 2000000;
                // 大きなDLLを同時に展開しすぎないよう、多コアでも並列数を抑える。
                var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, Math.Max(1, Environment.ProcessorCount / 2)), CancellationToken = Reloading.Token };
                Parallel.ForEach(files, options, file =>
                {
                    Slots.Wait(options.CancellationToken);
                    try
                    {
                        var asset = ReadInput(file.Path, CodeInspector.InputLimit(file.Rel), ref remainingBytes);
                        byte[] meta;
                        try { meta = ReadInput(file.Path + ".meta", CodeInspector.MaxTextBytes, ref remainingBytes); }
                        catch (FileNotFoundException) { meta = null; }
                        var key = InspectionCache.Key(file.Rel, asset, meta);
                        var report = again || limit <= 0 ? null : InspectionCache.Load(key);
                        var cached = report != null;
                        report ??= CodeInspector.InspectFile(file.Rel, asset, meta);
                        var entries = report.types.Count + report.members.Sum(m => 1L + m.refs.Count + m.hits.Count + (m.receivers?.Count ?? 0)) + report.links.Sum(l => 1L + l.to.Count + l.refs.Count);
                        if (!cached && !report.timedOut && limit > 0 && entries <= 100000) InspectionCache.Save(key, report, limit);
                        if (Interlocked.Add(ref remainingEntries, -entries) < 0) report.KeepHitsOnly();
                        results[file.Rel] = (key, report);
                    }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                    {
                        results[file.Rel] = ("", new FileReport { incomplete = true, unread = { $"調べられませんでした（{e.Message}）" } });
                    }
                    finally { Slots.Release(); }
                });
                if (limit > 0) InspectionCache.Trim(limit);
                var ordered = files.Select(f => (f.Rel, results[f.Rel].Report)).ToList();
                var inspection = new Inspection
                {
                    Findings = CodeInspector.Combine(ordered, truncated),
                    Unread = ordered.SelectMany(f => f.Report.unread.Select(u => $"{f.Rel}: {u}")).ToList(),
                    keys = results.ToDictionary(r => r.Key, r => r.Value.Key),
                };
                if (truncated) inspection.Unread.Add($"ファイル数が上限を超えたため、先頭の{MaxFiles}件だけ調べました");
                return inspection;
            }, Reloading.Token);
        }

        static byte[] ReadInput(string path, int limit, ref long remainingBytes)
        {
            using var stream = File.OpenRead(path);
            var size = stream.Length;
            if (size > limit) throw new IOException($"サイズが解析上限の{limit / 1024 / 1024}MBを超えています");
            if (Interlocked.Add(ref remainingBytes, -size) < 0) throw new IOException("1回の解析上限の512MBを超えています");
            using var reader = new BinaryReader(stream);
            var bytes = reader.ReadBytes((int)size);
            if (bytes.Length != size || size != stream.Length) throw new IOException("読み取り中にファイルの長さが変わりました");
            return bytes;
        }

        /// <summary>追加しようとしている中身が、調べた中身と同じか</summary>
        public bool Covers(List<ImportGuard.AddItem> plan) =>
            plan.Count == keys.Count && plan.All(i => keys.TryGetValue(i.Rel, out var key) && key == InspectionCache.Key(i.Rel, i.Asset, i.Meta));

        /// <summary>種類ごとに1行へまとめる</summary>
        public static string Summary(CodeKind kind, IEnumerable<CodeFinding> findings)
        {
            var list = findings.ToList();
            var what = list.Select(f => f.Hit.what).Distinct().ToList();
            var names = string.Join("、", what.Take(3).Select(w => w.Length > 40 ? w.Substring(0, 40) + "…" : w)) + (what.Count > 3 ? $"など{what.Count}種類" : "");
            // 接続先の一覧のように、動くきっかけに意味がないものには付けない
            var when = list.Select(f => f.Trigger).Distinct().Take(2).ToList();
            var timing = when.Count == 1 ? CodeInspector.TriggerText(when[0]) : "動くタイミングは処理ごとに異なります";
            return CodeInspector.KindText(kind) + (kind == CodeKind.Host ? "" : $"（{timing}）") + ": " + names;
        }

        public static string Describe(CodeFinding f)
        {
            var place = f.Route ?? f.Where;
            return $"{f.Hit.what}　{f.File}{(f.Hit.line > 0 ? $" {f.Hit.line}行目" : "")}　{CodeInspector.TriggerText(f.Trigger)}{(f.Ambiguous ? "（同じ名前のメソッドが多くて呼び出し元を絞れず、すぐ動くかもしれません）" : "")}{(string.IsNullOrEmpty(place) ? "" : "　" + place)}";
        }

        public string ClipboardText()
        {
            var sb = new StringBuilder();
            sb.AppendLine("Import Guardがコードを実行せずに読んだ結果（良し悪しの判定ではなく、見落としもあります）:");
            foreach (var f in Findings.Take(200)) sb.AppendLine($"- {(f.Attention ? "【要確認】" : "")}{CodeInspector.KindText(f.Hit.kind)}: {Describe(f)}");
            if (Findings.Count > 200) sb.AppendLine($"- ほか{Findings.Count - 200}件");
            if (Findings.Count == 0) sb.AppendLine(Unread.Count > 0 ? "- 読めた範囲では、知らせる対象の処理は見つかりませんでした（下の読めなかったところは調べていません）" : "- 知らせる対象の処理は見つかりませんでした");
            foreach (var u in Unread) sb.AppendLine("- 読めなかったところ: " + u);
            return sb.ToString();
        }
    }

    /// <summary>ファイルごとの解析結果。どのプロジェクトでも使い回せるよう、ユーザーごとの場所に置く</summary>
    static class InspectionCache
    {
        const string LimitKey = "Roseu7.ImportGuard.CacheLimitMB";
        const int DefaultLimit = 32;

        static readonly string Dir = Path.Combine(Path.GetDirectoryName(ImportGuard.ApprovedStore.FilePath), "inspection");

        public static long LimitBytes => EditorPrefs.GetInt(LimitKey, DefaultLimit) * 1024L * 1024L;

        public static string Key(string path, byte[] asset, byte[] meta)
        {
            // 解析のしかたは拡張子で変わる。規則を変えた版の結果とも混ざらないようにする
            var header = Encoding.UTF8.GetBytes($"{CodeInspector.Version}\n{Path.GetExtension(path.TrimEnd('.', ' ')).ToLowerInvariant()}\n{asset.Length}\n");
            using var sha = SHA256.Create();
            sha.TransformBlock(header, 0, header.Length, null, 0);
            sha.TransformBlock(asset, 0, asset.Length, null, 0);
            sha.TransformFinalBlock(meta ?? Array.Empty<byte>(), 0, meta?.Length ?? 0);
            return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
        }

        public static FileReport Load(string key)
        {
            var path = Path.Combine(Dir, key + ".json");
            try
            {
                if (!File.Exists(path) || new FileInfo(path).Length > MaxEntryBytes) return null;
                var report = JsonUtility.FromJson<FileReport>(File.ReadAllText(path));
                if (report?.members == null || report.types == null || report.unread == null ||
                    report.members.Any(m => m?.refs == null || m.hits == null || m.attributes == null) ||
                    report.links == null || report.links.Any(l => l?.to == null || l.refs == null || l.refs.Any(string.IsNullOrEmpty) || l.type == null || l.name == null || l.member < -1 || l.member >= report.members.Count || l.to.Any(t => t < 0 || t >= report.links.Count))) return null;
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow); // 最近使ったものを残すための印
                return report;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException)
            {
                return null; // 読めなければ調べ直すだけ
            }
        }

        const int MaxEntryBytes = 8 * 1024 * 1024;
        public static void Save(string key, FileReport report, long limit)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var path = Path.Combine(Dir, key + ".json");
                // 書きかけを別のUnityに読ませないよう、別名で書き切ってから置き換える
                var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    var json = JsonUtility.ToJson(report);
                    if (Encoding.UTF8.GetByteCount(json) > Math.Min(limit, MaxEntryBytes)) return;
                    File.WriteAllText(tmp, json);
                    if (File.Exists(path)) File.Replace(tmp, path, null);
                    else File.Move(tmp, path);
                }
                finally { if (File.Exists(tmp)) File.Delete(tmp); }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                // 保存できなくても、次に調べ直すだけ
            }
        }

        static List<FileInfo> Files() => Directory.Exists(Dir) ? new DirectoryInfo(Dir).GetFiles("*.json").ToList() : new List<FileInfo>();

        public static void Trim(long limit)
        {
            try
            {
                var files = Files().OrderByDescending(f => f.LastWriteTimeUtc).ToList();
                var total = 0L;
                foreach (var f in files)
                    if (total + f.Length > limit) f.Delete();
                    else total += f.Length;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                // 別のUnityが使っているなら、次の機会に減らす
            }
        }

        [SettingsProvider]
        static SettingsProvider Preferences()
        {
            var size = 0L;
            var count = 0;
            void Measure()
            {
                var files = Files();
                size = files.Sum(f => f.Length);
                count = files.Count;
            }
            return new SettingsProvider("Preferences/Import Guard", SettingsScope.User)
            {
                label = "Import Guard",
                keywords = new[] { "Import Guard", "パッケージの保留", "キャッシュ" },
                activateHandler = (_, _) => Measure(),
                guiHandler = _ =>
                {
                    EditorGUILayout.LabelField("調べた結果の保存", EditorStyles.boldLabel);
                    EditorGUILayout.LabelField("同じファイルを調べ直さずに済むよう、結果を保存しています。", EditorStyles.wordWrappedMiniLabel);
                    EditorGUILayout.LabelField("使用中", $"{size / 1024f / 1024f:0.0} MB（{count}ファイル分）");
                    EditorGUI.BeginChangeCheck();
                    var limit = EditorGUILayout.DelayedIntField(new GUIContent("上限（MB）", "超えたら、長く使っていないものから消します。0にすると保存しません。"), EditorPrefs.GetInt(LimitKey, DefaultLimit));
                    if (EditorGUI.EndChangeCheck())
                    {
                        EditorPrefs.SetInt(LimitKey, Mathf.Clamp(limit, 0, 10240));
                        Trim(LimitBytes);
                        Measure();
                    }
                    if (GUILayout.Button("保存した結果を消す", GUILayout.Width(160)))
                    {
                        Trim(0);
                        Measure();
                    }
                    EditorGUILayout.LabelField("消しても、前に追加して覚えている中身はそのまま残ります。", EditorStyles.wordWrappedMiniLabel);
                },
            };
        }
    }
}
