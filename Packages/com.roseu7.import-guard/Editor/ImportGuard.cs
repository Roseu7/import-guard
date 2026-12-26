using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Roseu7.ImportGuard
{
    /// <summary>
    /// .unitypackageの読み込みで入ってくるスクリプト・DLLと、Assetsの外（Packages/manifest.jsonなど）へ書き込むファイルを、
    /// コンパイルされる前にAssetsの外（プロジェクト直下のPackageQuarantine）へ移して保留する。人が「パッケージの保留」ウィンドウで追加を選んだものだけをプロジェクトへ書き込む。
    /// </summary>
    /// <remarks>
    /// AssetPostprocessorでは間に合わない（Unity 2022.3.22f1の実測で、OnPreprocessAsset/OnPostprocessAllAssetsより先に
    /// コンパイルとドメイン再読み込みが走り、[InitializeOnLoad]が実行される）。
    /// importPackageStartedの時点ではパッケージが Temp/Export Package/&lt;ランダム&gt;/&lt;GUID&gt;/ に展開済みで、
    /// まだAssetsへ写されていないため、そこから対象の項目を抜くとUnityはそれを写さずに読み込みを続ける。
    /// 画面ありの読み込みと画面なしの AssetDatabase.ImportPackage(path, false) の両方で同じ経路を通る。
    /// 画面ありではインポート画面が開いた時点でimportPackageStartedが呼ばれ、Cancelするとその回の保留を消す。
    /// Temp/Export Package はUnityの内部仕様なので、Unityを上げるときは保留が効くか確かめ直すこと。
    /// 保留先のフォルダの作りは「PackageQuarantine/&lt;日時&gt;/info.json」と「PackageQuarantine/&lt;日時&gt;/files/&lt;連番&gt;_&lt;ファイル名&gt;」。
    /// </remarks>
    [InitializeOnLoad]
    public static class ImportGuard
    {
        // .rspはコンパイラ引数（アナライザーの追加など）を変えられるので対象に含める
        static readonly string[] TargetExtensions = { ".cs", ".dll", ".winmd", ".dylib", ".so", ".asmdef", ".asmref", ".rsp" };
        const string PendingWindowKey = "Roseu7.ImportGuard.ShowWindow";
        // 「パッケージ名\n保留先のフォルダ」。Cancelの知らせが別のパッケージの保留を消さないよう、名前と組で持つ
        const string CurrentImportKey = "Roseu7.ImportGuard.CurrentImport";
        const string InfoFileName = "info.json";
        const string FilesDirName = "files";
        const string MenuPath = "Tools/パッケージの保留";

        // ほかのエディタ拡張がカレントディレクトリを変えても狂わないよう、プロジェクトの場所はAssetsから求める
        public static readonly string ProjectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        public static readonly string QuarantineRoot = Path.Combine(ProjectRoot, "PackageQuarantine");
        static readonly string ExtractRoot = Path.Combine(ProjectRoot, "Temp", "Export Package");

        [Serializable]
        class BatchRecord
        {
            public string packageName;
            public List<FileRecord> files = new List<FileRecord>();
            public List<string> rejected = new List<string>();
            public List<string> failed = new List<string>();
        }

        [Serializable]
        class FileRecord
        {
            public string stored;
            public string original;
            /// <summary>既知の理由。初めてなら空</summary>
            public string known;
        }

        public sealed class Batch
        {
            public string Dir;
            public string PackageName;
            public DateTime Time;
            /// <summary>保留したファイルの、元のプロジェクト相対パス（.metaを除く）</summary>
            public List<string> Files = new List<string>();
            /// <summary>元のパス → files/ の中での名前</summary>
            public Dictionary<string, string> StoredNames = new Dictionary<string, string>();
            /// <summary>元のパス → 既知の理由。初めてのファイルは入らない</summary>
            public Dictionary<string, string> KnownReasons = new Dictionary<string, string>();
            /// <summary>追加を許可せず展開先から除外した項目のpathname</summary>
            public List<string> Rejected = new List<string>();
            /// <summary>保留の途中で失敗した項目と理由</summary>
            public List<string> Failed = new List<string>();
            /// <summary>記録を読めなかったときの理由。読めたならnull</summary>
            public string Broken;
            public string FilesDir => Path.Combine(Dir, FilesDirName);
            public string StoredPath(string rel)
            {
                var stored = StoredNames[rel];
                if (string.IsNullOrEmpty(stored) || stored.TrimEnd('.', ' ').Length == 0 ||
                    stored != Path.GetFileName(stored) || stored.Contains('\\') || stored.Contains(':'))
                    throw new InvalidDataException($"保留ファイルの保存名が不正です: {stored}");
                return Path.Combine(FilesDir, stored);
            }
        }

        static ImportGuard()
        {
            AssetDatabase.importPackageStarted += OnImportPackageStarted;
            AssetDatabase.importPackageCompleted += _ => OnImportPackageFinished();
            AssetDatabase.importPackageFailed += (_, _) => OnImportPackageFinished();
            AssetDatabase.importPackageCancelled += OnImportPackageCancelled;
            // 読み込みの途中でドメイン再読み込みが挟まると完了の知らせより先にここへ来るので、SessionStateで持ち越した分を開く
            EditorApplication.delayCall += OpenWindowIfPending;
        }

        static void OpenWindowIfPending()
        {
            if (!SessionState.GetBool(PendingWindowKey, false)) return;
            SessionState.EraseBool(PendingWindowKey);
            ImportGuardWindow.Open();
        }

        static int importGeneration;

        static void OnImportPackageFinished()
        {
            importGeneration++;
            SessionState.EraseString(CurrentImportKey);
            OpenWindowIfPending();
        }

        // インポート画面でCancelしたなら何も読み込んでいないので、その回の保留は要らない
        static void OnImportPackageCancelled(string packageName)
        {
            importGeneration++;
            var current = SessionState.GetString(CurrentImportKey, "").Split('\n');
            // 開始の知らせは拡張子なしのフルパス、Cancelの知らせは名前だけを渡してくる（実測）ので、ファイル名でそろえて比べる
            if (current.Length != 2 || Path.GetFileName(current[0]) != Path.GetFileName(packageName)) return;
            SessionState.EraseString(CurrentImportKey);
            SessionState.EraseBool(PendingWindowKey);
            var name = Path.GetFileName(packageName);
            try
            {
                if (Directory.Exists(current[1])) Directory.Delete(current[1], true);
                Debug.Log($"[Import Guard] 「{name}」の読み込みがキャンセルされたので、保留していたファイルを削除しました。");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Import Guard] 「{name}」の読み込みはキャンセルされましたが、保留していたファイルを削除できませんでした。「パッケージの保留」ウィンドウから削除してください（{e.Message}）。");
            }
            ImportGuardWindow.ReloadOpenWindows();
        }

        static void OnImportPackageStarted(string packageName)
        {
            importGeneration++;
            SessionState.EraseString(CurrentImportKey);
            InspectPackage(packageName, true);
        }

        static void InspectPackage(string packageName, bool canRetry)
        {
            try
            {
                QuarantineExtracted(packageName, canRetry);
            }
            catch (Exception e)
            {
                BlockWholePackage(packageName, e);
            }
        }

        // 再試行に必要な展開情報を部分的に消さないよう、削除より先にディレクトリを退避する。
        static void Detach(string path)
        {
            var detached = Path.Combine(ProjectRoot, "Temp", "ImportGuard-" + Guid.NewGuid().ToString("N"));
            Directory.Move(path, detached);
            try { Directory.Delete(detached, true); }
            catch (Exception e) { Debug.LogWarning($"[Import Guard] 退避先を削除できませんでした: {detached}（{e.Message}）"); }
        }

        static void BlockWholePackage(string packageName, Exception error)
        {
            var name = Path.GetFileName(packageName);
            string reason;
            try
            {
                try { Detach(ExtractRoot); }
                catch (IOException) { Directory.Delete(ExtractRoot, true); }
                reason = $"予期しないエラーで、保留するかどうか判断できませんでした。安全のため、このパッケージの読み込みを丸ごと止めました（{error.Message}）。もう一度読み込むか配布元に確認してください。";
            }
            catch (Exception e2)
            {
                reason = $"予期しないエラーで保留できず、読み込みも止められませんでした。スクリプトが読み込まれた可能性があります（{error.Message} / {e2.Message}）。";
            }
            Debug.LogError($"[Import Guard] {name}: {reason}");
            try
            {
                var dir = CreateBatchDir();
                var record = new BatchRecord { packageName = name };
                record.failed.Add(reason);
                WriteRecord(dir, record);
                SessionState.SetString(CurrentImportKey, packageName + "\n" + dir);
            }
            catch (Exception e3)
            {
                Debug.LogError($"[Import Guard] {name}: 失敗の記録も書けませんでした（{e3.Message}）。");
            }
            SessionState.SetBool(PendingWindowKey, true);
            EditorUtility.DisplayDialog("パッケージの保留に失敗", $"{name}\n{reason}", "OK");
        }

        static void QuarantineExtracted(string packageName, bool canRetry)
        {
            var name = Path.GetFileName(packageName);
            // 1回の読み込みで展開フォルダが2つ作られ（実測）、どちらから写すかは分からないので両方から抜く。
            // 読み込みが終わるとUnityがTemp/Export Packageを片付けるので、ここにあるのは今回の展開だけ
            var entries = Directory.Exists(ExtractRoot)
                ? new DirectoryInfo(ExtractRoot).GetDirectories().SelectMany(d => d.GetDirectories()).ToList()
                : new List<DirectoryInfo>();
            if (entries.Count == 0 || entries.Any(e => !File.Exists(Path.Combine(e.FullName, "pathname"))))
            {
                if (!canRetry)
                    throw new InvalidDataException("Unityの展開先を確認できません。インポート画面が開いたらCancelを押してください。");

                // 2022.3.22f1では開始通知の後、Unityがコピーする前にdelayCallが走る。
                // 別の読み込みに切り替わった場合はその展開先を操作しない。
                var generation = importGeneration;
                Debug.LogWarning($"[Import Guard] {name}: 展開先を確認できないため再試行します。");
                EditorApplication.delayCall += () =>
                {
                    if (generation == importGeneration) InspectPackage(packageName, false);
                };
                return;
            }

            // 1周目: 各項目を読んで対象かどうかを決める。まだ移さない
            var rejected = new List<string>();
            var failed = new List<string>();
            var targets = new List<(DirectoryInfo Entry, string AssetPath)>();
            var requireReview = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                string raw = null;
                try
                {
                    // pathnameの2行目以降に付加情報が入るパッケージがあるので1行目だけ使う
                    using (var reader = new StreamReader(Path.Combine(entry.FullName, "pathname")))
                    {
                        var line = new StringBuilder();
                        int c;
                        while ((c = reader.Read()) >= 0 && c != '\r' && c != '\n')
                        {
                            if (line.Length >= 32768) throw new InvalidDataException("書き込み先のパスが長すぎます");
                            line.Append((char)c);
                        }
                        raw = line.ToString();
                    }
                    // 本体の書き込み先が.metaの項目だけを除外する。通常の付随ファイルasset.metaは残す。
                    var assetPath = IsMetaPath(raw) ? null : NormalizeInProject(raw.Trim());
                    if (assetPath == null || IsMetaPath(assetPath))
                    {
                        // プロジェクト外を指す項目も、保留先からはみ出すので移さない。
                        if (!rejected.Contains(raw)) rejected.Add(raw);
                        entry.Delete(true);
                        continue;
                    }
                    if (!File.Exists(Path.Combine(entry.FullName, "asset"))) continue;
                    // どちらのGUIDをUnityが採用するかに依存しない。拡張子が変わる場合は既知の中身でも確認する。
                    var folderGuid = entry.Name;
                    var metaGuid = MetaGuid(Path.Combine(entry.FullName, "asset.meta"));
                    var folderDest = ExistingPath(folderGuid);
                    var sameGuid = string.Equals(folderGuid, metaGuid, StringComparison.OrdinalIgnoreCase);
                    var metaDest = sameGuid ? folderDest : ExistingPath(metaGuid);
                    var byPath = IsTarget(assetPath);
                    if (!byPath && !IsGuardedExisting(folderDest) && !IsGuardedExisting(metaDest)) continue;
                    if (!byPath || (!sameGuid && metaGuid != null) || DifferentExtension(assetPath, folderDest) ||
                        DifferentExtension(assetPath, metaDest))
                        requireReview.Add(assetPath);
                    targets.Add((entry, assetPath));
                }
                catch (Exception e)
                {
                    DropFailedEntry(packageName, entry, raw, e, failed);
                }
            }
            if (targets.Count == 0 && rejected.Count == 0 && failed.Count == 0) return;

            // Windowsは大文字と小文字を区別しないので、Foo.csとfoo.csは同じ場所として扱う
            var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // 元のパス → 既知の理由（初めてならnull）
            var firstPrints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var conflicts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var approved = ApprovedStore.LoadHashes();
            foreach (var (entry, assetPath) in targets)
            {
                var assetFile = Path.Combine(entry.FullName, "asset");
                var metaFile = Path.Combine(entry.FullName, "asset.meta");
                // 指紋はguidを除くので、guidも合わせて同じ項目かを見る。guidだけ違う項目もUnityは別のアセットとして扱う
                string print;
                try { print = Fingerprint(assetFile, metaFile) + "\n" + MetaGuid(metaFile); }
                catch (Exception) { print = null; }
                // 2つの展開フォルダの同じ項目は中身も同じ。同じ場所に中身の違う項目があるなら、先頭が既知でも残りを素通りさせない
                if (firstPrints.TryGetValue(assetPath, out var first))
                {
                    if (print == null || first == null || print != first)
                    {
                        conflicts.Add(assetPath);
                        known[assetPath] = null;
                    }
                    continue;
                }
                firstPrints[assetPath] = print;
                known[assetPath] = requireReview.Contains(assetPath) ? null : KnownReason(assetFile, metaFile, assetPath, approved);
            }
            foreach (var c in conflicts)
                failed.Add($"同じ場所に複数のファイルがあり、中身の一致を確認できませんでした。配布元に確かめてください（{c}）");
            if (rejected.Count == 0 && failed.Count == 0 && known.Values.All(r => r != null))
            {
                Debug.Log($"[Import Guard] 「{name}」のスクリプト・DLLなど{known.Count}件は保留せずに読み込みます。どれもプロジェクトにあるものか前に追加したものと同じ中身です。\n" +
                          string.Join("\n", known.Select(k => $"{k.Key}（{k.Value}）")));
                return;
            }

            // 2周目: 1件でも初めてのものがあれば全部保留する。知っているものだけ先に入ると、残りがないせいでコンパイルエラーになりやすいため
            string batchDir = null;
            var seq = 0;
            var moved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // 元のパス → files/ の中での名前
            foreach (var (entry, assetPath) in targets)
            {
                try
                {
                    batchDir ??= CreateBatchDir();
                    if (!moved.ContainsKey(assetPath))
                    {
                        // 元のフォルダ構造のまま置くと、深いパッケージでパスの長さの上限を超え、UnityのMonoで読めないことがある（実測）。
                        // 平らに並べて、元の場所はinfo.jsonに持つ
                        var stored = $"{++seq:D3}_{Path.GetFileName(assetPath)}";
                        var dest = Path.Combine(batchDir, FilesDirName, stored);
                        Directory.CreateDirectory(Path.GetDirectoryName(dest));
                        File.Move(Path.Combine(entry.FullName, "asset"), dest);
                        // 本体を移した時点で記録する。.metaの移動に失敗しても、本体が一覧から漏れないようにするため
                        moved.Add(assetPath, stored);
                        var metaFile = Path.Combine(entry.FullName, "asset.meta");
                        if (File.Exists(metaFile)) File.Move(metaFile, dest + ".meta");
                    }
                    // 項目ごと消すと、Unityはこのアセットを写さずに残りの読み込みを続ける
                    entry.Delete(true);
                }
                catch (Exception e)
                {
                    DropFailedEntry(packageName, entry, assetPath, e, failed);
                }
            }

            batchDir ??= CreateBatchDir();
            var batchRecord = new BatchRecord { packageName = name, rejected = rejected, failed = failed };
            batchRecord.files.AddRange(moved.Select(m => new FileRecord { stored = m.Value, original = m.Key, known = known.TryGetValue(m.Key, out var r) ? r : null }));
            WriteRecord(batchDir, batchRecord);
            SessionState.SetString(CurrentImportKey, packageName + "\n" + batchDir);

            // ログしか見ないAIのエージェントが、Missing Scriptを壊れたものと思って消さないよう、ここにも書いておく
            var log = new StringBuilder(moved.Count > 0
                ? $"[Import Guard] 「{name}」のスクリプト・DLLなど{moved.Count}件をコンパイルの前に保留しました。メニュー「{MenuPath}」で確かめて追加か削除を選んでください。" +
                  $"追加するまでプレハブがMissing Scriptになることがありますが、そのコンポーネントは消さないでください。" +
                  "このあとUnityが「Package does not contain valid asset for: …」とエラーを出すことがあります。保留したファイルによるものなので問題ありません。" +
                  $"\n保留先: {batchDir}"
                : $"[Import Guard] 「{name}」に保留できなかった項目があります。メニュー「{MenuPath}」で確かめてください。");
            foreach (var p in moved.Keys) log.Append("\n").Append(p);
            if (rejected.Count > 0 || failed.Count > 0)
                Debug.LogError(log + "\n" + string.Join("\n", rejected.Select(RejectionText).Concat(failed)));
            else
                Debug.LogWarning(log.ToString());
            SessionState.SetBool(PendingWindowKey, true);
        }

        // 移せなかったものも読み込ませない。素通りさせると保留の意味がなくなる
        static void DropFailedEntry(string packageName, DirectoryInfo entry, string label, Exception error, List<string> failed)
        {
            label ??= entry.Name;
            // 2つの展開フォルダに同じ項目があるので、捨てられた失敗は1回だけ記録する
            var alreadyRecorded = failed.Any(f => f.StartsWith(label + ": ", StringComparison.Ordinal));
            try
            {
                Detach(entry.FullName);
            }
            catch (Exception moveError)
            {
                var path = entry.FullName;
                var generation = importGeneration;
                EditorApplication.delayCall += () =>
                {
                    if (generation != importGeneration) return;
                    try { Detach(path); }
                    catch (Exception e) { BlockWholePackage(packageName, new IOException($"{moveError.Message} / {e.Message}", e)); }
                };
                if (!alreadyRecorded) failed.Add($"{label}: 保留できなかったため、展開先からの除外を再試行します（{error.Message}）。");
                return;
            }
            if (!alreadyRecorded) failed.Add($"{label}: 保留できなかったため展開先から除外しました（{error.Message}）");
        }

        /// <summary>保留せずに通してよい既知の中身なら、その理由。初めてならnull</summary>
        static string KnownReason(string assetFile, string metaFile, string assetPath, HashSet<string> approved)
        {
            // Assetsの外は、同じ中身でも置かれた状況で意味が変わる（manifest.jsonなど）ので、毎回保留する
            if (!assetPath.StartsWith("Assets/", StringComparison.Ordinal) || !IsTarget(assetPath)) return null;
            try
            {
                var fingerprint = Fingerprint(assetFile, metaFile);
                var existing = RestorePath(metaFile);
                if (DifferentExtension(assetPath, existing)) return null;
                if (existing != null)
                {
                    var existingFull = Path.Combine(ProjectRoot, existing);
                    if (Fingerprint(existingFull, existingFull + ".meta") == fingerprint) return "プロジェクトに同じものがあります";
                }
                return approved.Contains(fingerprint) ? "前に追加したものと同じです" : null;
            }
            catch (Exception)
            {
                // 判定できないなら初めてとして扱う。保留する側に倒れるだけなので、ここでは知らせない
                return null;
            }
        }

        /// <summary>
        /// 本体と.metaの中身から作る指紋。DLLは.metaのラベル（RoslynAnalyzer）しだいでコンパイル中に動くので、本体が同じでも.metaが違えば別物にする。
        /// パッケージごとに変わるguidと作成時刻の行だけは除く
        /// </summary>
        public static string Fingerprint(string assetFile, string metaFile)
        {
            using var asset = File.OpenRead(assetFile);
            return Fingerprint(asset, ReadMeta(metaFile));
        }

        static byte[] ReadMeta(string path)
        {
            try
            {
                using var file = File.OpenRead(path);
                if (file.Length > CodeInspector.MaxTextBytes) throw new InvalidDataException(".metaが4MBを超えています");
                using var reader = new BinaryReader(file);
                var bytes = reader.ReadBytes((int)file.Length);
                if (bytes.Length != file.Length) throw new IOException(".metaの読み取り中に長さが変わりました");
                return bytes;
            }
            catch (FileNotFoundException) { return null; }
        }

        static IEnumerable<string> MetaLines(byte[] bytes)
        {
            if (bytes == null) yield break;
            // 短い.metaでもファイル全体が入る量を確保し、従来のBOM判定と読み込み境界を保つ。
            using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, true,
                Math.Min(1024, Math.Max(128, bytes.Length)));
            string line;
            while ((line = reader.ReadLine()) != null) yield return line;
        }

        static string Fingerprint(byte[] asset, byte[] metadata)
        {
            using var hash = System.Security.Cryptography.SHA256.Create();
            hash.TransformBlock(asset, 0, asset.Length, null, 0);
            return FinishFingerprint(hash, metadata);
        }

        static string Fingerprint(Stream asset, byte[] metadata)
        {
            using var hash = System.Security.Cryptography.SHA256.Create();
            var buffer = new byte[(int)Math.Min(65536, Math.Max(1, asset.Length))];
            int n;
            while ((n = asset.Read(buffer, 0, buffer.Length)) != 0) hash.TransformBlock(buffer, 0, n, null, 0);
            return FinishFingerprint(hash, metadata);
        }

        static readonly byte[] Separator = { 0 };

        static string FinishFingerprint(System.Security.Cryptography.SHA256 hash, byte[] metadata)
        {
            // 既存の承認記録と同じ順序（本体、区切りの0、メタデータ）で、本体の複製を作らずに計算する。
            var meta = string.Join("\n", MetaLines(metadata).Where(l => !l.StartsWith("guid:") && !l.StartsWith("timeCreated:")));
            var tail = Encoding.UTF8.GetBytes(meta);
            hash.TransformBlock(Separator, 0, 1, null, 0);
            hash.TransformBlock(tail, 0, tail.Length, null, 0);
            hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return InspectionCache.Hex(hash.Hash);
        }

        static bool IsMetaPath(string path) => path.Trim().TrimEnd('.', ' ').EndsWith(".meta", StringComparison.OrdinalIgnoreCase);

        internal static string RejectionText(string path) => IsMetaPath(path)
            ? $"書き込み先が.metaのため除外しました: {path}"
            : $"プロジェクトの外を指すため除外しました: {path}";

        static bool DifferentExtension(string path, string existing) => existing != null &&
            !string.Equals(Path.GetExtension(path.TrimEnd('.', ' ')), Path.GetExtension(existing), StringComparison.OrdinalIgnoreCase);

        // Assetsの外（Packages/manifest.jsonやpackage.jsonなど）は、Package Managerにネットからコードを取りに行かせられるので拡張子に関係なく保留する。
        // Windowsは書き込むときに末尾のドットと空白を落とす（evil.cs. → evil.cs）ので、落とした形で拡張子を見る
        internal static bool IsTarget(string assetPath)
        {
            return !assetPath.StartsWith("Assets/", StringComparison.Ordinal) || HasTargetExtension(assetPath);
        }

        static bool HasTargetExtension(string path)
        {
            var effective = path.TrimEnd('.', ' ');
            return TargetExtensions.Any(e => effective.EndsWith(e, StringComparison.OrdinalIgnoreCase));
        }

        // Packagesにある既存ファイルは場所だけで対象にしない。VPMで入れたツールの.unitypackage版は素材のGUIDも同じなので、画像まで毎回保留してしまう。
        // package.jsonは依存先を変えてコードを取りに行かせられるので対象に残す
        static bool IsGuardedExisting(string existing) => existing != null &&
            (HasTargetExtension(existing) || string.Equals(Path.GetFileName(existing), "package.json", StringComparison.OrdinalIgnoreCase));

        /// <summary>pathnameをプロジェクト相対の / 区切りにそろえる。プロジェクトの外を指すならnull</summary>
        static string NormalizeInProject(string pathname)
        {
            var full = Path.GetFullPath(Path.Combine(ProjectRoot, pathname));
            if (!full.StartsWith(ProjectRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
            return Path.GetRelativePath(ProjectRoot, full).Replace('\\', '/');
        }

        // パッケージ名は長いことが多く、パスの長さの上限に当たりやすいのでフォルダ名には入れずinfo.jsonに持つ
        static string CreateBatchDir()
        {
            Directory.CreateDirectory(QuarantineRoot);
            var gitignore = Path.Combine(QuarantineRoot, ".gitignore");
            if (!File.Exists(gitignore)) File.WriteAllText(gitignore, "*\n");
            var baseName = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
            var dir = Path.Combine(QuarantineRoot, baseName);
            for (var i = 2; Directory.Exists(dir); i++) dir = Path.Combine(QuarantineRoot, $"{baseName}_{i}");
            Directory.CreateDirectory(dir);
            return dir;
        }

        // 書きかけで止まっても壊れた記録が残らないよう、別名で書き切ってから置き換える
        static void WriteRecord(string batchDir, BatchRecord record)
        {
            var path = Path.Combine(batchDir, InfoFileName);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonUtility.ToJson(record, true));
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        public static List<Batch> LoadBatches()
        {
            if (!Directory.Exists(QuarantineRoot)) return new List<Batch>();
            return Directory.GetDirectories(QuarantineRoot).Select(LoadBatch).OrderByDescending(b => b.Time).ToList();
        }

        // 1回分の記録が壊れていても、ほかの回の表示を止めない
        static Batch LoadBatch(string dir)
        {
            var batch = new Batch { Dir = dir, PackageName = Path.GetFileName(dir), Time = Directory.GetCreationTime(dir) };
            try
            {
                var record = JsonUtility.FromJson<BatchRecord>(File.ReadAllText(Path.Combine(dir, InfoFileName)));
                if (record == null || string.IsNullOrEmpty(record.packageName)) throw new InvalidDataException("記録が空です");
                batch.PackageName = record.packageName;
                foreach (var f in record.files)
                {
                    if (string.IsNullOrEmpty(f.original) || string.IsNullOrEmpty(f.stored)) throw new InvalidDataException("ファイルの記録が欠けています");
                    batch.StoredNames.Add(f.original, f.stored);
                    // 追加操作より前に自動解析が保留ファイルを読むため、読み込み時に検証する。
                    batch.StoredPath(f.original);
                    if (!string.IsNullOrEmpty(f.known)) batch.KnownReasons.Add(f.original, f.known);
                }
                batch.Files = batch.StoredNames.Keys.OrderBy(p => p).ToList();
                batch.Rejected = record.rejected ?? new List<string>();
                batch.Failed = record.failed ?? new List<string>();
            }
            catch (Exception e)
            {
                batch.Files.Clear();
                batch.StoredNames.Clear();
                batch.KnownReasons.Clear();
                batch.Broken = $"記録を読めませんでした（{e.Message}）。中身はフォルダを開いて確かめてください。このパッケージは追加できません。";
            }
            return batch;
        }

        /// <summary>
        /// 保留中のほかの回について、既知かどうかを判定し直す。ある回を追加すると、同じ中身を含むほかの回が既知に変わるため。
        /// 既知に変わっても自動では追加しない（追加するかどうかは、回ごとに人が決める）
        /// </summary>
        public static void RefreshKnownReasons()
        {
            var approved = ApprovedStore.LoadHashes();
            foreach (var batch in LoadBatches().Where(b => b.Broken == null && b.Files.Count > 0))
            {
                try
                {
                    var record = new BatchRecord { packageName = batch.PackageName, rejected = batch.Rejected, failed = batch.Failed };
                    var changed = false;
                    foreach (var rel in batch.Files)
                    {
                        var src = batch.StoredPath(rel);
                        var reason = KnownReason(src, src + ".meta", rel, approved);
                        batch.KnownReasons.TryGetValue(rel, out var before);
                        changed |= reason != before;
                        record.files.Add(new FileRecord { stored = batch.StoredNames[rel], original = rel, known = reason });
                    }
                    if (changed) WriteRecord(batch.Dir, record);
                }
                catch (Exception e)
                {
                    // 判定し直せなくても、前の判定のまま保留が続くだけなので、知らせるだけにする
                    Debug.LogWarning($"[Import Guard] 「{batch.PackageName}」に同じ中身があるかを判定し直せませんでした（{e.Message}）。");
                }
            }
        }

        public sealed class AddItem
        {
            public string Rel;
            internal byte[] Asset;
            internal byte[] Meta;
            /// <summary>プロジェクト相対の書き込み先</summary>
            public string Dest;
            /// <summary>書き込み先にファイルがある</summary>
            public bool Overwrite;
            /// <summary>書き込み先のファイルと本体・.metaが同じで、書いても何も変わらない</summary>
            public bool Same;
        }

        /// <summary>追加したときの読み出し元と書き込み先。記録が壊れたり書き換えられたりしていても、保留先のフォルダの外やプロジェクトの外には触らない</summary>
        public static List<AddItem> PlanAdd(Batch batch)
        {
            var items = ReadItems(batch).ToList();
            var duplicate = items.GroupBy(i => i.Dest, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
            if (duplicate != null) throw new InvalidDataException($"同じ場所に書き込むファイルが複数あるため追加を中止しました: {duplicate.Key}");
            return items;
        }

        static IEnumerable<AddItem> ReadItems(Batch batch)
        {
            // 確認から書き込みまで全件のバイト列を保持するので、確保する前に合計を制限する。
            long remaining = Inspection.MaxBatchBytes;
            foreach (var rel in batch.Files)
            {
                var src = batch.StoredPath(rel);
                var meta = ReadMeta(src + ".meta");
                using var reader = File.OpenRead(src);
                var length = reader.Length;
                remaining -= meta?.Length ?? 0;
                if (length > remaining) throw new InvalidDataException("追加対象の合計が512MBを超えるため、保留したまま追加を中止しました。");
                remaining -= length;
                var asset = Inspection.ReadExact(reader, (int)length);
                var dest = RestorePath(meta) ?? NormalizeInProject(rel);
                if (dest == null || dest.StartsWith("PackageQuarantine/", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"書き込み先がプロジェクトの外か保留先のフォルダの中なので追加を中止しました: {rel}");
                var destFull = Path.Combine(ProjectRoot, dest);
                var overwrite = File.Exists(destFull);
                yield return new AddItem
                {
                    Rel = rel, Asset = asset, Meta = meta, Dest = dest, Overwrite = overwrite,
                    Same = overwrite && SameContent(asset, meta, destFull)
                };
            }
        }

        static bool SameContent(byte[] asset, byte[] meta, string destFull)
        {
            try
            {
                // 指紋はguidを除くので、guidも比べる。.metaごと上書きするため、guidが変わるとほかのアセットからの参照が切れる
                return Fingerprint(asset, meta) == Fingerprint(destFull, destFull + ".meta")
                       && MetaGuid(meta) == MetaGuid(destFull + ".meta");
            }
            catch (Exception)
            {
                // 比べられないなら「中身が変わる上書き」として見せる。確認画面で目立つ側に倒れるだけ
                return false;
            }
        }

        /// <summary>
        /// 確認画面で見せた計画どおりにプロジェクトへ書き込む。書き込みの途中で失敗したら、件数と原因を添えて例外を投げ、保留中のファイルは残す。
        /// 書き込みは済んだが後始末に問題があったときは、その知らせを返す
        /// </summary>
        public static string Add(Batch batch, List<AddItem> plan)
        {
            // 全件を先に照合し、照合後の差し替えも反映されないよう確認時のバイト列だけを使う。
            // nullの本体は空ファイルと区別する。Spanに変換する前に元のSequenceEqualと同じ検査を行う。
            static bool Equal(byte[] first, byte[] second)
            {
                if (first == null) throw new ArgumentNullException(nameof(first));
                if (second == null) throw new ArgumentNullException(nameof(second));
                return first.AsSpan().SequenceEqual(second);
            }
            const string changed = "確認中に保留ファイルか追加先が変わったため、追加を中止しました。内容をもう一度確認してください。";
            if (batch.Files.Count != plan.Count) throw new InvalidDataException(changed);
            var index = 0;
            foreach (var now in ReadItems(batch))
            {
                var item = plan[index++];
                if (item.Rel != now.Rel || item.Dest != now.Dest || item.Overwrite != now.Overwrite ||
                    item.Same != now.Same || !Equal(item.Asset, now.Asset) ||
                    (item.Meta == null) != (now.Meta == null) || (item.Meta != null && !Equal(item.Meta, now.Meta)))
                    throw new InvalidDataException(changed);
            }

            var done = 0;
            foreach (var item in plan)
            {
                var dest = Path.Combine(ProjectRoot, item.Dest);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    // パッケージの読み込みでも同じ場所は上書きされるので、上書きで書き込む
                    File.WriteAllBytes(dest, item.Asset);
                    if (item.Meta != null) File.WriteAllBytes(dest + ".meta", item.Meta);
                    done++;
                }
                catch (Exception e)
                {
                    throw new IOException($"{plan.Count}件中{done}件を追加したところで止まりました。\n止まったファイル: {item.Dest}\n理由: {e.Message}\n保留していたファイルは残してあります。原因を取り除いてからもう一度追加できます。", e);
                }
            }
            var warnings = new List<string>();
            // 人が確かめて追加した中身を覚えておき、同じ中身が次に来たら保留せずに通す
            try
            {
                ApprovedStore.Add(plan
                    .Where(i => i.Dest.StartsWith("Assets/", StringComparison.Ordinal))
                    .Select(i => new ApprovedEntry { hash = Fingerprint(i.Asset, i.Meta), file = i.Dest, package = batch.PackageName, added = DateTime.Now.ToString("yyyy/MM/dd HH:mm") }), plan.Count);
            }
            catch (Exception e)
            {
                warnings.Add($"追加した中身を覚えられませんでした（{e.Message}）。次に同じ中身が来たときも保留します。");
            }
            AssetDatabase.Refresh();
            try
            {
                Directory.Delete(batch.Dir, true);
            }
            catch (Exception e)
            {
                warnings.Add($"保留していたファイルを削除できませんでした（{e.Message}）。開いているファイルを閉じてから「パッケージの保留」ウィンドウで削除してください。");
            }
            RefreshKnownReasons();
            return warnings.Count == 0 ? null : $"{plan.Count}件の追加は終わりました。\n" + string.Join("\n", warnings);
        }

        [Serializable]
        public class ApprovedEntry
        {
            public string hash;
            public string file;
            public string package;
            public string added;
        }

        /// <summary>
        /// 人が追加した中身の指紋の一覧。別のプロジェクトでも同じ中身を通せるよう、ユーザーごとの場所に置く。
        /// 壊れて読めないときは空として扱う（保留する側に倒れる）
        /// </summary>
        public static class ApprovedStore
        {
            [Serializable]
            class Store
            {
                public List<ApprovedEntry> entries = new List<ApprovedEntry>();
            }

            public static readonly string FilePath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ImportGuard", "approved.json");

            public static List<ApprovedEntry> Load()
            {
                if (!File.Exists(FilePath)) return new List<ApprovedEntry>();
                try
                {
                    var entries = JsonUtility.FromJson<Store>(File.ReadAllText(FilePath))?.entries ?? new List<ApprovedEntry>();
                    entries.RemoveAll(e => string.IsNullOrEmpty(e.hash));
                    return entries;
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[Import Guard] 前に追加した中身の一覧を読めませんでした（{FilePath}: {e.Message}）。すべて初めてのものとして扱います。");
                    return new List<ApprovedEntry>();
                }
            }

            public static HashSet<string> LoadHashes() => new HashSet<string>(Load().Select(e => e.hash));

            public static void Add(IEnumerable<ApprovedEntry> added) => Add(added, planCount: 0);

            internal static void Add(IEnumerable<ApprovedEntry> added, int planCount)
            {
                var entries = Load();
                // 公開APIの列挙子は、次の要素を返す前に前の要素を書き換えることがある。
                // 先にまとめてよいのは、自分で1件ずつ生成する場合と既に配列で渡された場合だけ。
                const int directLimit = 4;
                var candidates = planCount > directLimit ? added.ToArray() : added as ApprovedEntry[];
                // 少数なら、既存の指紋すべてのハッシュ値を計算するより直接の比較が軽い。
                if (candidates != null && candidates.Length > directLimit && Array.IndexOf(candidates, null) < 0)
                {
                    // 履歴全体の索引を作らず、今回の候補だけを記録する。先に出た項目の順と内容を残す。
                    var pending = new HashSet<string>(candidates.Length);
                    foreach (var a in candidates) pending.Add(a.hash);
                    foreach (var e in entries)
                        if (pending.Remove(e.hash) && pending.Count == 0) break;
                    foreach (var a in candidates)
                        if (pending.Remove(a.hash)) entries.Add(a);
                }
                else
                {
                    foreach (var a in candidates ?? added)
                    {
                        var i = 0;
                        while (i < entries.Count && entries[i].hash != a.hash) i++;
                        if (i == entries.Count) entries.Add(a);
                    }
                }
                Save(entries);
            }

            public static void Remove(string hash) => Save(Load().Where(e => e.hash != hash).ToList());

            public static void Clear() => Save(new List<ApprovedEntry>());

            static void Save(List<ApprovedEntry> entries)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonUtility.ToJson(new Store { entries = entries }, true));
                if (File.Exists(FilePath)) File.Delete(FilePath);
                File.Move(tmp, FilePath);
            }
        }

        // 同じGUIDのアセットが別の場所にあれば、Unityの読み込みと同じくそちらを更新する（GUIDの重複を作らない）
        static string RestorePath(string metaPath) => RestorePath(ReadMeta(metaPath));

        static string RestorePath(byte[] metadata) => ExistingPath(MetaGuid(metadata));

        static string ExistingPath(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return null;
            var existing = AssetDatabase.GUIDToAssetPath(guid);
            return !string.IsNullOrEmpty(existing) && File.Exists(Path.Combine(ProjectRoot, existing)) ? existing : null;
        }

        static string MetaGuid(string metaPath)
        {
            // 画像を含む全項目を調べるため、大きな.metaもGUIDの行までしか読まない。
            try { return File.ReadLines(metaPath).FirstOrDefault(l => l.StartsWith("guid:", StringComparison.Ordinal))?.Substring(5).Trim(); }
            catch (FileNotFoundException) { return null; }
        }

        static string MetaGuid(byte[] meta)
        {
            var guidLine = MetaLines(meta).FirstOrDefault(l => l.StartsWith("guid:"));
            return guidLine?.Substring(5).Trim();
        }

        public static void Discard(Batch batch) => Directory.Delete(batch.Dir, true);

        public static (bool Clean, string Text) ScanWithDefender(Batch batch)
        {
            var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Windows Defender", "MpCmdRun.exe");
            var psi = new ProcessStartInfo(exe, $"-Scan -ScanType 3 -File \"{batch.FilesDir}\" -DisableRemediation")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            // 片方を読み切ってからもう片方を読むと、後のほうのバッファが詰まって両者が待ち合い、固まることがある
            var stdoutTask = p.StandardOutput.ReadToEndAsync();
            var stderrTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(120_000))
            {
                p.Kill();
                return (false, $"{DateTime.Now:HH:mm:ss} 2分たっても検査が終わらなかったので止めました");
            }
            var output = (stdoutTask.Result + stderrTask.Result).Trim();
            // MpCmdRunの終了コード: 0=検出なし、2=検出または検査エラー（公式ドキュメントで両者を区別していない）
            return p.ExitCode switch
            {
                0 => (true, $"{DateTime.Now:HH:mm:ss} 脅威は見つかりませんでした。Defenderは新しい悪意のあるスクリプトをほとんど見つけられないので、中身の確認は別に必要です。\n{output}"),
                2 => (false, $"{DateTime.Now:HH:mm:ss} 脅威が見つかったか検査でエラーが起きました。下の詳細でどちらか確かめるまで追加しないでください。\n{output}"),
                _ => (false, $"{DateTime.Now:HH:mm:ss} 検査できませんでした（終了コード{p.ExitCode}）\n{output}"),
            };
        }

        /// <summary>
        /// 追加した瞬間にエディタで動きうるコードか。Editorフォルダの下にあるか、UnityEditorを使うC#なら印を付ける。
        /// 相談で見る順番を決めるための目安で、DLLやasmdefの中までは見ない
        /// </summary>
        static bool IsEditorCode(Batch batch, string rel)
        {
            if (rel.Split('/').Any(s => s.Equals("Editor", StringComparison.OrdinalIgnoreCase))) return true;
            if (!rel.TrimEnd('.', ' ').EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return false;
            try
            {
                using var reader = new StreamReader(batch.StoredPath(rel));
                return reader.BaseStream.Length <= CodeInspector.MaxTextBytes && reader.ReadToEnd().Contains("UnityEditor");
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static string ClipboardText(Batch batch, string inspection, string scanResult)
        {
            var sb = new StringBuilder();
            sb.AppendLine($".unitypackage「{batch.PackageName}」の読み込みで保留したスクリプト・DLLなどの一覧です。悪意のある処理や怪しい取得先（gitのURLや独自のレジストリ）がないか確認してください。" +
                          "【エディタ拡張】の印があるものは追加した瞬間にUnityで動くので、特に念入りに見てください。");
            sb.AppendLine("（ファイルの場所の一覧だけで中身は入っていません。ファイルを読めないAIに相談するときは保留したファイルを添付してください）");
            sb.AppendLine($"保留先のフォルダ: {batch.FilesDir}");
            if (batch.Broken != null) sb.AppendLine("記録の問題: " + batch.Broken);
            // 確かめるべき初めてのファイルを先に書き、既知のものは後ろにまとめる。それぞれの中では、すぐ動くエディタ拡張を先に、あとは連番（パッケージの中の順）で並べる
            var ordered = batch.Files.Select(f => (File: f, Editor: IsEditorCode(batch, f)))
                .OrderBy(f => !f.Editor).ThenBy(f => batch.StoredNames[f.File], StringComparer.Ordinal).ToList();
            var fresh = ordered.Where(f => !batch.KnownReasons.ContainsKey(f.File)).ToList();
            var known = ordered.Where(f => batch.KnownReasons.ContainsKey(f.File)).ToList();
            string Mark(bool editor) => editor ? "【エディタ拡張】" : "";
            if (fresh.Count > 0)
            {
                sb.AppendLine("初めてのファイル（保留先の絶対パス ← 元の場所）:");
                foreach (var (rel, editor) in fresh) sb.AppendLine($"- {Mark(editor)}{batch.StoredPath(rel)} ← {rel}");
            }
            if (known.Count > 0)
            {
                sb.AppendLine("プロジェクトにあるものか前に追加したものと同じ中身のファイル:");
                foreach (var (rel, editor) in known) sb.AppendLine($"- {Mark(editor)}{batch.StoredPath(rel)} ← {rel}（{batch.KnownReasons[rel]}）");
            }
            if (batch.Failed.Count > 0)
            {
                sb.AppendLine("保留に失敗した項目:");
                foreach (var f in batch.Failed) sb.AppendLine("- " + f);
            }
            if (batch.Rejected.Count > 0)
            {
                sb.AppendLine("読み込みから除外した項目:");
                foreach (var r in batch.Rejected) sb.AppendLine("- " + RejectionText(r));
            }
            if (inspection != null) sb.Append(inspection);
            if (!string.IsNullOrEmpty(scanResult))
            {
                sb.AppendLine("Defenderの検査結果:");
                sb.AppendLine(scanResult);
            }
            return sb.ToString();
        }
    }
}
