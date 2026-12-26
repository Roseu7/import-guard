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
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
            var size = stream.Length;
            if (size > limit) throw new IOException($"サイズが解析上限の{limit / 1024 / 1024}MBを超えています");
            if (Interlocked.Add(ref remainingBytes, -size) < 0) throw new IOException("1回の解析上限の512MBを超えています");
            return ReadExact(stream, (int)size);
        }

        // 呼び出し元で長さと上限を確認済みの同じハンドルから読む。短いReadをEOFと取り違えない。
        internal static byte[] ReadExact(FileStream stream, int size)
        {
            var bytes = new byte[size];
            for (var at = 0; at < size;)
            {
                var read = stream.Read(bytes, at, size - at);
                if (read == 0) throw new IOException("読み取り中にファイルの長さが変わりました");
                at += read;
            }
            if (size != stream.Length) throw new IOException("読み取り中にファイルの長さが変わりました");
            return bytes;
        }

        /// <summary>追加しようとしている中身が、調べた中身と同じか</summary>
        public bool Covers(List<ImportGuard.AddItem> plan) =>
            plan.Count == keys.Count && plan.All(i => keys.TryGetValue(i.Rel, out var key) && key == InspectionCache.Key(i.Rel, i.Asset, i.Meta));

        /// <summary>種類ごとに1行へまとめる</summary>
        public static string Summary(CodeKind kind, IEnumerable<CodeFinding> findings)
        {
            var names = new HashSet<string>();
            var first = new List<string>(3);
            CodeTrigger? when = null;
            var mixed = false;
            foreach (var finding in findings)
            {
                var name = finding.Hit.what;
                if (names.Add(name) && first.Count < 3) first.Add(name);
                if (when == null) when = finding.Trigger;
                else if (when != finding.Trigger) mixed = true;
            }
            var text = string.Join("、", first.Select(w => w.Length > 40 ? w.Substring(0, 40) + "…" : w)) + (names.Count > 3 ? $"など{names.Count}種類" : "");
            // 接続先の一覧のように、動くきっかけに意味がないものには付けない
            var timing = !mixed && when.HasValue ? CodeInspector.TriggerText(when.Value) : "動くタイミングは処理ごとに異なります";
            return CodeInspector.KindText(kind) + (kind == CodeKind.Host ? "" : $"（{timing}）") + ": " + text;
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
            // TransformFinalBlockは入力のコピーを返す。大きな.metaは本体と同様に複製せず渡す。
            if (meta != null) sha.TransformBlock(meta, 0, meta.Length, null, 0);
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return Hex(sha.Hash);
        }

        internal static string Hex(byte[] bytes) => string.Create(bytes.Length * 2, bytes, (text, data) =>
        {
            const string digits = "0123456789abcdef";
            for (var i = 0; i < data.Length; i++)
            {
                text[i * 2] = digits[data[i] >> 4];
                text[i * 2 + 1] = digits[data[i] & 15];
            }
        });

        // 同じファイルの読み取りと利用日時の更新が競合すると、再解析と再保存を繰り返してしまう。
        // このエディター内での排他に限る。別プロセスとの競合には引き続き一時ファイルと置換を使う。
        // キーごとにロックを保持し続けず、固定数に分けて別のファイルは並列に扱う。
        static readonly object[] Gates = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();
        static object Gate(string key) => Gates[key.GetHashCode() & (Gates.Length - 1)];

        // 整理の列挙から削除まで、同じエディターで新しく公開した結果を古い一覧で消さない。
        // 読み書きはキーのロックを取ってから共有で入る。整理はこのロックだけを排他で使う。
        static readonly ReaderWriterLockSlim Catalog = new ReaderWriterLockSlim();

        public static FileReport Load(string key)
        {
            var path = Path.Combine(Dir, key + ".json");
            lock (Gate(key))
            {
                Catalog.EnterReadLock();
                try { return Restore(path); }
                finally { Catalog.ExitReadLock(); }
            }
        }

        static FileReport Restore(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                string json;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1))
                {
                    var length = stream.Length;
                    if (length > MaxEntryBytes) return null;
                    json = CodeInspector.Decode(Inspection.ReadExact(stream, (int)length));
                }
                var report = JsonUtility.FromJson<FileReport>(json);
                if (report?.members == null || report.types == null || report.unread == null || report.links == null) return null;
                foreach (var m in report.members)
                    if (m?.refs == null || m.hits == null || m.attributes == null) return null;
                foreach (var link in report.links)
                {
                    if (link?.to == null || link.refs == null || link.type == null || link.name == null ||
                        link.member < -1 || link.member >= report.members.Count) return null;
                    foreach (var name in link.refs) if (string.IsNullOrEmpty(name)) return null;
                    foreach (var i in link.to) if (i < 0 || i >= report.links.Count) return null;
                }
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
                    // 一時ファイルの書き込み中は別の読み取りを止めず、公開する瞬間だけ排他する。
                    lock (Gate(key))
                    {
                        Catalog.EnterReadLock();
                        try
                        {
                            if (File.Exists(path)) File.Replace(tmp, path, null);
                            else File.Move(tmp, path);
                            tmp = null; // 公開後は移動元がない。失敗したときだけ残ったファイルを調べる。
                        }
                        finally { Catalog.ExitReadLock(); }
                    }
                }
                finally { if (tmp != null && File.Exists(tmp)) File.Delete(tmp); }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                // 保存できなくても、次に調べ直すだけ
            }
        }

        static FileInfo[] Files() => Directory.Exists(Dir) ? new DirectoryInfo(Dir).GetFiles("*.json") : Array.Empty<FileInfo>();

        public static void Trim(long limit)
        {
            Catalog.EnterWriteLock();
            try
            {
                var files = Files();
                var total = 0L;
                foreach (var f in files)
                {
                    total = checked(total + f.Length);
                    if (total > limit) break;
                }
                if (total <= limit) return;
                total = 0;
                foreach (var f in files.OrderByDescending(f => f.LastWriteTimeUtc))
                    if (total + f.Length > limit)
                        f.Delete();
                    else total += f.Length;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                // 別のUnityが使っているなら、次の機会に減らす
            }
            finally { Catalog.ExitWriteLock(); }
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
                count = files.Length;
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
