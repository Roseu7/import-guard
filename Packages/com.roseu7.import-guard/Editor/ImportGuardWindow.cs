using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.UIElements;
using Debug = UnityEngine.Debug;

namespace Roseu7.ImportGuard
{
    public class ImportGuardWindow : EditorWindow
    {
        const int CollapsedFileCount = 8;

        readonly Dictionary<string, (bool Clean, string Text)> scanResults = new Dictionary<string, (bool Clean, string Text)>();
        readonly HashSet<string> expanded = new HashSet<string>();
        readonly Dictionary<string, (BatchStamp Stamp, Task<Inspection> Task)> inspections = new Dictionary<string, (BatchStamp, Task<Inspection>)>();

        // LoadBatchesとStartは毎回新しいオブジェクトを返す。完了結果と保留記録を別々のキーにして、
        // 同じディレクトリでの再解析や再読み込みでも、古い表示を引き継がず一緒に解放できるようにする。
        readonly ConditionalWeakTable<ImportGuard.Batch, BatchView> views = new ConditionalWeakTable<ImportGuard.Batch, BatchView>();
        readonly ConditionalWeakTable<Inspection, InspectionView> results = new ConditionalWeakTable<Inspection, InspectionView>();

        sealed class BatchView
        {
            public string Summary;
            public List<string> Files;
            public float Width;
            public (string Label, float PathTop, float Bottom)[] Rows;
        }

        sealed class InspectionView
        {
            public List<FindingGroup> Attention, Others;
            public int OtherCount;
        }

        sealed class FindingGroup
        {
            public string Key, Label, Timing;
            public CodeFinding[] First;
            public int Count;
        }

        bool inspecting;
        List<ImportGuard.Batch> batches = new List<ImportGuard.Batch>();
        List<ImportGuard.ApprovedEntry> approved = new List<ImportGuard.ApprovedEntry>();
        bool showApproved;
        bool showHelp;
        Vector2 scroll;
        Vector2 approvedScroll;
        [NonSerialized] GUIStyle heading, countStyle;
        bool proSkin;

        [MenuItem("Tools/パッケージの保留")]
        public static void Open()
        {
            var w = GetWindow<ImportGuardWindow>("パッケージの保留");
            w.minSize = new Vector2(600, 360);
            w.showApproved = false;
            w.showHelp = false;
            w.scroll = Vector2.zero;
            w.Reload();
        }

        public static void ReloadOpenWindows()
        {
            foreach (var w in Resources.FindObjectsOfTypeAll<ImportGuardWindow>()) w.Reload();
        }

        // 描画のたびにディスクを走査すると重いので、開いたとき・前に出たとき・操作のあとだけ読み直す
        void OnEnable() => Reload();
        void OnFocus() => Reload();

        void Reload()
        {
            batches = ImportGuard.LoadBatches();
            // 新しく追加したものを上に出す
            approved = ImportGuard.ApprovedStore.Load();
            approved.Reverse();
            var active = new HashSet<string>(batches.Where(b => b.Files.Count > 0).Select(b => b.Dir));
            foreach (var dir in inspections.Keys.Where(d => !active.Contains(d)).ToList())
            {
                inspections.Remove(dir);
                scanResults.Remove(dir);
            }
            foreach (var batch in batches) Inspect(batch, false);
            Repaint();
        }

        // 解析タスクと同じ期間だけ、順序、保存名、長さと更新時刻を持つ。ファイル本体は保持しない。
        sealed class BatchStamp
        {
            public struct Entry
            {
                public string Relative, Stored;
                public (long Length, long Ticks) Body, Sidecar;
            }

            public readonly int Count;
            public readonly Entry[] Files;

            BatchStamp(ImportGuard.Batch batch)
            {
                Count = batch.Files.Count;
                Files = new Entry[Math.Min(Count, Inspection.MaxFiles)];
            }

            static (long, long) Read(string path)
            {
                var file = new FileInfo(path);
                return file.Exists ? (file.Length, file.LastWriteTimeUtc.Ticks) : (-1L, 0L);
            }

            public static BatchStamp Capture(ImportGuard.Batch batch, BatchStamp before)
            {
                var result = before != null && before.Count == batch.Files.Count ? before : new BatchStamp(batch);
                for (var i = 0; i < result.Files.Length; i++)
                {
                    var rel = batch.Files[i];
                    var stored = batch.StoredNames[rel];
                    var old = before != null && i < before.Files.Length ? before.Files[i] : default;
                    var samePath = old.Relative == rel && old.Stored == stored;
                    var path = batch.StoredPath(rel);
                    var body = Read(path);
                    var sidecar = Read(path + ".meta");
                    if (result == before)
                    {
                        if (samePath && body == old.Body && sidecar == old.Sidecar) continue;
                        // 最初の相違までは比較済み。途中で例外になっても前の記録を書き換えない。
                        result = new BatchStamp(batch);
                        Array.Copy(before.Files, result.Files, i);
                    }
                    result.Files[i] = new Entry { Relative = rel, Stored = stored, Body = body, Sidecar = sidecar };
                }
                return result;
            }
        }

        void Inspect(ImportGuard.Batch batch, bool again)
        {
            if (batch.Files.Count == 0) return;
            var found = inspections.TryGetValue(batch.Dir, out var before);
            var stamp = BatchStamp.Capture(batch, before.Stamp);
            if (found)
            {
                if (before.Stamp != stamp) scanResults.Remove(batch.Dir);
                else if (!again && !before.Task.IsFaulted && !before.Task.IsCanceled) return;
            }
            inspections[batch.Dir] = (stamp, Inspection.Start(batch, again));
            lastCompleted = -1;
            inspecting = true;
        }

        void Update()
        {
            if (!inspecting) return;
            var completed = inspections.Values.Count(i => i.Task.IsCompleted);
            if (completed == lastCompleted && completed != inspections.Count) return;
            lastCompleted = completed;
            inspecting = completed != inspections.Count;
            Repaint();
        }

        int lastCompleted;

        Inspection Result(ImportGuard.Batch batch) =>
            inspections.TryGetValue(batch.Dir, out var i) && i.Task.Status == TaskStatus.RanToCompletion ? i.Task.Result : null;

        void OnGUI()
        {
            // EditorStylesから複製した文字色はテーマを切り替えても自動で変わらない。
            if (heading == null || proSkin != EditorGUIUtility.isProSkin)
            {
                proSkin = EditorGUIUtility.isProSkin;
                heading = new GUIStyle(EditorStyles.boldLabel) { wordWrap = true };
                countStyle = new GUIStyle(EditorStyles.label) { alignment = TextAnchor.MiddleRight };
            }
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                if (GUILayout.Toggle(!showApproved, $"保留中  {batches.Count}", EditorStyles.toolbarButton, GUILayout.Width(104))) showApproved = false;
                if (GUILayout.Toggle(showApproved, $"承認履歴  {approved.Count}", EditorStyles.toolbarButton, GUILayout.Width(120))) showApproved = true;
                GUILayout.FlexibleSpace();
                showHelp = GUILayout.Toggle(showHelp, "ヘルプ", EditorStyles.toolbarButton, GUILayout.Width(64));
            }
            if (showHelp)
                EditorGUILayout.HelpBox(
                    ".unitypackage内のスクリプト、DLL、Assets外のファイルなどをコンパイル前に保留します。\n" +
                    "VCC経由の導入や手動コピーは対象外です。保留中は一部の機能が使えません。\n" +
                    "静的解析は処理と実行タイミングの推定です。追加前に配布元と内容を確認してください。", MessageType.Info);
            if (showApproved)
            {
                DrawApproved();
                return;
            }
            if (batches.Count == 0)
            {
                GUILayout.Space(12);
                EditorGUILayout.LabelField("保留中のパッケージはありません。", EditorStyles.boldLabel);
                EditorGUILayout.LabelField("Import Guardは有効です。");
                return;
            }

            EditorGUILayout.LabelField("閉じても保留は続きます。追加前にMissing Scriptのコンポーネントを削除しないでください。", EditorStyles.wordWrappedLabel);
            scroll = EditorGUILayout.BeginScrollView(scroll);
            foreach (var batch in batches) DrawBatch(batch);
            EditorGUILayout.EndScrollView();
        }

        void DrawApproved()
        {
            if (approved.Count == 0)
            {
                EditorGUILayout.LabelField("承認履歴はありません。");
                return;
            }
            EditorGUILayout.LabelField(
                "承認はこのPCの全プロジェクトで有効です。取り消しても追加済みのファイルは残ります。プロジェクト内と同じ内容は引き続き保留の対象外です。",
                EditorStyles.wordWrappedLabel);
            approvedScroll = EditorGUILayout.BeginScrollView(approvedScroll);
            foreach (var e in approved)
            {
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        EditorGUILayout.LabelField(new GUIContent(e.package + "　" + e.added, e.hash), EditorStyles.wordWrappedMiniLabel);
                        if (GUILayout.Button("承認を取り消す", EditorStyles.miniButton, GUILayout.Width(110)))
                        {
                            ImportGuard.ApprovedStore.Remove(e.hash);
                            Reload();
                            GUIUtility.ExitGUI();
                        }
                    }
                    EditorGUILayout.LabelField(e.file, EditorStyles.wordWrappedLabel);
                }
            }
            EditorGUILayout.EndScrollView();
            if (GUILayout.Button("すべての承認を取り消す…", GUILayout.Width(180)))
            {
                if (Confirmation.Ask("承認の取り消し", $"すべての承認（{approved.Count}件）を取り消しますか？",
                    "このPCの全プロジェクトに適用されます。追加済みのファイルは削除されません。", "すべて取り消す"))
                {
                    ImportGuard.ApprovedStore.Clear();
                    Reload();
                }
                GUIUtility.ExitGUI();
            }
        }

        void DrawBatch(ImportGuard.Batch batch)
        {
            using var _ = new EditorGUILayout.VerticalScope(EditorStyles.helpBox);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField(batch.PackageName, heading);
                GUILayout.Label(batch.Time.ToString("yyyy/MM/dd HH:mm"), EditorStyles.miniLabel, GUILayout.ExpandWidth(false));
            }

            if (batch.Broken != null) EditorGUILayout.HelpBox(batch.Broken, MessageType.Error);
            if (!views.TryGetValue(batch, out var view))
            {
                var summary = $"{batch.Files.Count}ファイル（{Summary(batch.Files)}）";
                var fresh = batch.Files.Count - batch.KnownReasons.Count;
                if (batch.KnownReasons.Count > 0)
                    summary += $"　初回 {fresh}件 / 同一内容 {batch.KnownReasons.Count}件";
                // どちらの組も元の順序のままにして、初めてのものを先に見せる。
                var ordered = new List<string>(batch.Files.Count);
                foreach (var file in batch.Files)
                    if (!batch.KnownReasons.ContainsKey(file)) ordered.Add(file);
                if (batch.KnownReasons.Count > 0)
                    foreach (var file in batch.Files)
                        if (batch.KnownReasons.ContainsKey(file)) ordered.Add(file);
                views.Add(batch, view = new BatchView { Summary = summary, Files = ordered });
            }
            if (batch.Files.Count > 0) EditorGUILayout.LabelField(view.Summary, EditorStyles.wordWrappedLabel);
            if (batch.Failed.Count > 0)
                EditorGUILayout.HelpBox("保留に失敗した項目があります。\n" + string.Join("\n", batch.Failed), MessageType.Error);
            if (batch.Rejected.Count > 0)
                EditorGUILayout.HelpBox(string.Join("\n", batch.Rejected.Select(PackagePath.RejectionText)), MessageType.Warning);

            DrawInspection(batch);
            if (batch.Files.Count > 0) DrawDivider();
            if (batch.Files.Count > 0 && Foldout(batch, "files", $"ファイル一覧（{batch.Files.Count}件）"))
            {
                var all = expanded.Contains(batch.Dir);
                DrawFiles(batch, view, all ? view.Files.Count : Mathf.Min(view.Files.Count, CollapsedFileCount));
                if (batch.Files.Count > CollapsedFileCount && GUILayout.Button(all ? $"先頭{CollapsedFileCount}件のみ表示" : $"残り{batch.Files.Count - CollapsedFileCount}件を表示", EditorStyles.miniButton, GUILayout.Width(140)))
                {
                    if (!expanded.Remove(batch.Dir)) expanded.Add(batch.Dir);
                }
            }

            var hasScan = scanResults.TryGetValue(batch.Dir, out var scan);
            // 検出なし以外（検出・検査エラー・起動失敗）はすべて赤で目立たせる
            if (hasScan) EditorGUILayout.HelpBox(scan.Text, scan.Clean ? MessageType.None : MessageType.Error);

            DrawDivider();
            // 確かめる操作を左、決める操作を右に分けて、追加と削除を押し間違えないようにする
            using (new EditorGUILayout.HorizontalScope())
            {
                // ファイルを渡すとfilesの中を開いた状態になる（フォルダを渡すとその親が開く）
                if (GUILayout.Button("フォルダを開く"))
                    EditorUtility.RevealInFinder(batch.Files.Count > 0 ? batch.StoredPath(batch.Files[0]) : batch.Dir);
                if (GUILayout.Button(new GUIContent("レポートをコピー", "保留先のパス、ファイル一覧、解析結果、失敗の記録をコピーします。ファイル本体は含みません。")))
                {
                    EditorGUIUtility.systemCopyBuffer = ImportGuard.ClipboardText(batch, Result(batch)?.ClipboardText(), hasScan ? scan.Text : null);
                    ShowNotification(new GUIContent("コピーしました"), 1.5);
                }
                if (Application.platform == RuntimePlatform.WindowsEditor && batch.Files.Count > 0 && GUILayout.Button("Defenderで検査"))
                {
                    EditorUtility.DisplayProgressBar("Defender", "保留したファイルを検査しています", 0.5f);
                    try { scanResults[batch.Dir] = ImportGuard.ScanWithDefender(batch); }
                    catch (Exception e) { scanResults[batch.Dir] = (false, $"{DateTime.Now:HH:mm:ss} 検査できませんでした（Defenderを起動できませんでした）: {e.Message}"); }
                    finally { EditorUtility.ClearProgressBar(); }
                }
                GUILayout.FlexibleSpace();
                GUILayout.Space(24);
                // モーダルを開くとIMGUIのレイアウトが作り直されるので、キャンセル時も描画を抜ける。
                if (GUILayout.Button(batch.Files.Count > 0 ? "削除…" : "この記録を削除…"))
                {
                    if (ConfirmDiscard(batch))
                    {
                        try
                        {
                            ImportGuard.Discard(batch);
                            scanResults.Remove(batch.Dir);
                        }
                        catch (Exception e)
                        {
                            EditorUtility.DisplayDialog("削除できませんでした", $"保留していたファイルを削除できませんでした（{e.Message}）。中のファイルを開いているアプリを閉じてからもう一度削除してください。", "OK");
                        }
                        Reload();
                    }
                    GUIUtility.ExitGUI();
                }
                using (new EditorGUI.DisabledScope(batch.Files.Count == 0))
                {
                    if (GUILayout.Button($"{batch.Files.Count}件を追加…"))
                    {
                        TryAdd(batch, hasScan ? scan : ((bool, string)?)null);
                        GUIUtility.ExitGUI();
                    }
                }
            }
        }

        void DrawFiles(ImportGuard.Batch batch, BatchView view, int count)
        {
            // 大量のファイルを展開しても、折り返し位置の計算は幅が変わったときだけ行う。
            var width = Mathf.Max(100, position.width - 52);
            if (view.Width != width || view.Rows == null || view.Rows.Length < count)
            {
                view.Width = width;
                view.Rows = new (string, float, float)[count];
                var bottom = 0f;
                for (var i = 0; i < count; i++)
                {
                    var rel = view.Files[i];
                    var name = rel.Substring(rel.LastIndexOf('/') + 1);
                    var label = batch.KnownReasons.TryGetValue(rel, out var reason) ? $"{name}　（{reason}）" : name;
                    var pathTop = bottom + EditorStyles.wordWrappedLabel.CalcHeight(new GUIContent(label), width) + 2;
                    bottom = pathTop + EditorStyles.wordWrappedMiniLabel.CalcHeight(new GUIContent(rel), width) + 6;
                    view.Rows[i] = (label, pathTop, bottom);
                }
            }
            var area = EditorGUILayout.GetControlRect(false, view.Rows[count - 1].Bottom);
            var top = 0f;
            for (var i = 0; i < count; i++)
            {
                var (label, pathTop, bottom) = view.Rows[i];
                if (Event.current.type == EventType.Repaint && area.y + bottom >= scroll.y && area.y + top <= scroll.y + position.height)
                    EditorGUI.LabelField(new Rect(area.x, area.y + top, area.width, pathTop - top - 2), label, EditorStyles.wordWrappedLabel);
                // スクロールでテキスト選択の対象が別の行に移らないよう、コントロールの順序は固定する。
                EditorGUI.SelectableLabel(new Rect(area.x, area.y + pathTop, area.width, bottom - pathTop - 6), view.Files[i], EditorStyles.wordWrappedMiniLabel);
                top = bottom;
            }
        }

        static void DrawDivider()
        {
            var line = EditorGUILayout.GetControlRect(false, 6);
            if (Event.current.type != EventType.Repaint) return;
            var scale = EditorGUIUtility.pixelsPerPoint;
            line.y = Mathf.Floor(line.center.y * scale) / scale;
            line.height = 1f / scale;
            EditorGUI.DrawRect(line, EditorGUIUtility.isProSkin ? new Color(1, 1, 1, 0.16f) : new Color(0, 0, 0, 0.22f));
        }

        void DrawInspection(ImportGuard.Batch batch)
        {
            if (!inspections.TryGetValue(batch.Dir, out var inspection)) return;
            DrawDivider();
            if (!inspection.Task.IsCompleted)
            {
                EditorGUILayout.LabelField("静的解析中…", EditorStyles.boldLabel);
                return;
            }
            var result = Result(batch);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField(new GUIContent("静的解析結果", "コードを実行せずに推定した結果です。安全性は保証されません。"), EditorStyles.boldLabel);
                if (GUILayout.Button("再解析", EditorStyles.miniButton, GUILayout.Width(64))) Inspect(batch, true);
            }
            if (result == null)
            {
                EditorGUILayout.HelpBox($"解析できませんでした（{inspection.Task.Exception?.GetBaseException().Message ?? "中断"}）。", MessageType.Error);
                return;
            }

            if (!results.TryGetValue(result, out var view))
            {
                view = new InspectionView
                {
                    Attention = GroupFindings(result.Attention, "warn"),
                    OtherCount = result.Findings.Count(f => !f.Attention),
                };
                results.Add(result, view);
            }
            if (result.Unread.Count > 0 && Foldout(batch, "unread", $"解析できなかった項目（{result.Unread.Count}件）",
                EditorGUIUtility.IconContent("console.warnicon.sml").image))
                foreach (var u in result.Unread) EditorGUILayout.LabelField(u, EditorStyles.wordWrappedLabel);

            if (view.Attention.Count > 0)
            {
                EditorGUILayout.LabelField("要確認", EditorStyles.boldLabel);
                DrawFindings(batch, view.Attention);
            }
            else if (result.Unread.Count == 0)
                EditorGUILayout.LabelField("要確認の項目はありません。安全性を保証するものではありません。", EditorStyles.wordWrappedLabel);
            if (view.OtherCount > 0 && Foldout(batch, "others", $"その他の検出結果（{view.OtherCount}件）"))
                DrawFindings(batch, view.Others ??= GroupFindings(result.Findings.Where(f => !f.Attention), "other"));
        }

        bool Foldout(ImportGuard.Batch batch, string key, string label, Texture icon = null, FindingGroup group = null)
        {
            key = batch.Dir + "\n" + key;
            var open = expanded.Contains(key);
            var row = EditorGUILayout.GetControlRect(false, 20);
            var now = EditorGUI.Foldout(row, open, icon == null ? label : "", true);
            if (icon != null)
            {
                GUI.DrawTexture(new Rect(row.x + 14, row.y + 2, 16, 16), icon, ScaleMode.ScaleToFit);
                GUI.Label(new Rect(row.x + 32, row.y, row.width - 32, row.height), label, EditorStyles.boldLabel);
            }
            if (group != null)
            {
                GUI.Label(new Rect(row.xMax - 264, row.y, 192, row.height), group.Timing);
                GUI.Label(new Rect(row.xMax - 72, row.y, 70, row.height), $"{group.Count}件", countStyle);
            }
            if (now && !open) expanded.Add(key);
            if (!now && open) expanded.Remove(key);
            return now;
        }

        // 接続先の文字列には実行タイミングを付けない。
        static List<FindingGroup> GroupFindings(IEnumerable<CodeFinding> findings, string group) =>
            findings.GroupBy(f => (Kind: f.Hit.kind, When: f.Hit.kind == CodeKind.Host ? CodeTrigger.Unknown : f.Trigger))
                .OrderByDescending(g => g.Key.When == CodeTrigger.OnAdd)
                .Select(g => new FindingGroup
                {
                    Key = group + g.Key, Label = CodeInspector.KindText(g.Key.Kind),
                    Timing = g.Key.Kind == CodeKind.Host ? "" : CodeInspector.TriggerText(g.Key.When),
                    First = g.Take(50).ToArray(), Count = g.Count(),
                }).ToList();

        void DrawFindings(ImportGuard.Batch batch, List<FindingGroup> groups)
        {
            using var _ = new EditorGUI.IndentLevelScope();
            foreach (var kind in groups)
            {
                if (!Foldout(batch, kind.Key, kind.Label, group: kind)) continue;
                using var details = new EditorGUI.IndentLevelScope();
                foreach (var f in kind.First)
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        EditorGUILayout.LabelField(f.Hit.what, EditorStyles.wordWrappedLabel);
                        // DLLは開いても読めないので、行番号のあるスクリプトだけ
                        if (f.Hit.line > 0 && GUILayout.Button("開く", EditorStyles.miniButton, GUILayout.Width(48)))
                            InternalEditorUtility.OpenFileAtLineExternal(batch.StoredPath(f.File), f.Hit.line);
                    }
                    var location = f.Hit.line > 0 ? $"{f.File}:{f.Hit.line}" : f.File;
                    var route = f.Route ?? f.Where;
                    EditorGUILayout.LabelField(string.IsNullOrEmpty(route) ? location : location + "\n" + route, EditorStyles.wordWrappedMiniLabel);
                    if (f.Ambiguous) EditorGUILayout.LabelField("同名の呼び出し元が複数あり、追加時に実行される可能性があります。", EditorStyles.wordWrappedLabel);
                    GUILayout.Space(4);
                }
                if (kind.Count > kind.First.Length) EditorGUILayout.LabelField($"ほか{kind.Count - kind.First.Length}件", EditorStyles.miniLabel);
            }
        }

        static bool ConfirmDiscard(ImportGuard.Batch batch) =>
            Confirmation.Ask("保留の削除", batch.Files.Count > 0
                    ? $"「{batch.PackageName}」の保留ファイル{batch.Files.Count}件を削除しますか？"
                    : $"「{batch.PackageName}」の記録を削除しますか？",
                "この操作は元に戻せません。元の.unitypackageとインポート済みの素材は残ります。", "削除する");

        void TryAdd(ImportGuard.Batch batch, (bool Clean, string Text)? scan)
        {
            try
            {
                var plan = ImportGuard.PlanAdd(batch);
                if (!ConfirmAdd(batch, plan, Result(batch), scan)) return;
                var warning = ImportGuard.Add(batch, plan);
                if (warning != null)
                {
                    EditorUtility.DisplayDialog("追加は終わりました", warning, "OK");
                }
                else
                {
                    scanResults.Remove(batch.Dir);
                    ShowNotification(new GUIContent($"{plan.Count}件を追加しました"), 2);
                }
            }
            catch (Exception e)
            {
                scanResults.Remove(batch.Dir);
                EditorUtility.DisplayDialog("追加できませんでした", e.Message, "OK");
            }
            Reload();
        }

        static readonly char[] PathSuffix = { '.', ' ' };

        static string Summary(List<string> files)
        {
            int outside = 0, cs = 0, dll = 0, winmd = 0, native = 0, byGuid = 0, settings = 0;
            foreach (var file in files)
            {
                if (!file.StartsWith("Assets/", StringComparison.Ordinal)) { outside++; continue; }
                var path = file.TrimEnd(PathSuffix);
                if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) cs++;
                else if (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) dll++;
                else if (path.EndsWith(".winmd", StringComparison.OrdinalIgnoreCase)) winmd++;
                else if (path.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".so", StringComparison.OrdinalIgnoreCase)) native++;
                else if (ImportGuard.IsTarget(file)) settings++;
                else byGuid++;
            }
            var parts = new List<string>();
            if (cs > 0) parts.Add($"C# {cs}");
            if (dll > 0) parts.Add($"DLL {dll}");
            if (winmd > 0) parts.Add($"WinMD {winmd}");
            if (native > 0) parts.Add($"ネイティブプラグイン {native}");
            if (settings > 0) parts.Add($"コンパイル設定 {settings}");
            if (byGuid > 0) parts.Add($"既存の保留対象とGUID一致 {byGuid}");
            if (outside > 0) parts.Add($"Assets外 {outside}");
            return string.Join(" / ", parts);
        }

        static bool ConfirmAdd(ImportGuard.Batch batch, List<ImportGuard.AddItem> plan, Inspection inspection, (bool Clean, string Text)? scan)
        {
            var changed = plan.Where(p => p.Overwrite && !p.Same).Select(p => p.Dest).ToList();
            var same = plan.Count(p => p.Same);
            var added = plan.Count(p => !p.Overwrite);
            var outside = plan.Where(p => !p.Dest.StartsWith("Assets/", StringComparison.Ordinal)).Select(p => p.Dest).ToList();
            var counts = new List<string>();
            if (added > 0) counts.Add($"新規 {added}件");
            if (changed.Count > 0) counts.Add($"上書き {changed.Count}件");
            if (same > 0) counts.Add($"変更なし {same}件");
            var msg = new StringBuilder(string.Join(" / ", counts)).AppendLine();
            if (scan.HasValue && !scan.Value.Clean) msg.AppendLine("注意：Defenderで脅威を検出したか、検査に失敗しました。");
            if (batch.Failed.Count > 0 || batch.Rejected.Count > 0) msg.AppendLine("注意：保留失敗または除外された項目があります。");
            if (inspection == null) msg.AppendLine("注意：解析結果がありません。");
            else if (!inspection.Covers(plan)) msg.AppendLine("注意：未解析または解析後に変更されたファイルがあります。");
            else
            {
                if (inspection.Unread.Count > 0) msg.AppendLine($"注意：解析できなかった項目 {inspection.Unread.Count}件");
                if (inspection.Attention.Any())
                {
                    msg.AppendLine().AppendLine("要確認");
                    foreach (var g in GroupFindings(inspection.Attention, "warn"))
                        msg.AppendLine($"・{g.Label}（{g.Timing}）{g.Count}件");
                }
            }
            if (changed.Count > 0) msg.Append("\n上書きするファイル\n").Append(List(changed));
            if (outside.Count > 0) msg.Append("\nAssets外への書き込み\n").Append(List(outside));
            msg.Append("\nインポート画面でチェックを外した保留項目も追加されます。");
            msg.Append("\nエディタ拡張は追加直後に実行される場合があります。");
            // Assetsの外は毎回保留するため、自動承認の対象と混同させない。
            if (outside.Count < plan.Count)
                msg.Append("\nAssets内の同じ内容は、このPCの全プロジェクトで自動承認されます。");
            if (outside.Count > 0) msg.Append("\nAssets外のファイルは次回も保留します。");
            return Confirmation.Ask("プロジェクトに追加", $"「{batch.PackageName}」の{plan.Count}件を追加しますか？", msg.ToString(), "追加する");
        }

        static string List(List<string> paths) =>
            string.Join("\n", paths.Take(6).Select(p => "・" + p)) + (paths.Count > 6 ? $"\n…ほか{paths.Count - 6}件\n" : "\n");

        // DisplayDialogのボタンを入れ替えるとEscでも実行される。明示的に実行ボタンを押したときだけ確定する。
        sealed class Confirmation : EditorWindow
        {
            public static bool Ask(string title, string question, string message, string action)
            {
                var dialog = CreateInstance<Confirmation>();
                dialog.titleContent = new GUIContent(title);
                const float width = 540;
                const int headingSize = 16;
                var headingStyle = new GUIStyle(EditorStyles.wordWrappedLabel) { fontSize = headingSize };
                var height = headingStyle.CalcHeight(new GUIContent(question), width - 60)
                    + EditorStyles.wordWrappedLabel.CalcHeight(new GUIContent(message), width - 60);
                var size = new Vector2(width, Mathf.Clamp(height + 90, 160, 520));
                var center = focusedWindow != null ? focusedWindow.position.center : EditorGUIUtility.GetMainWindowPosition().center;
                dialog.minSize = new Vector2(420, 150);
                dialog.position = new Rect(center - size / 2, size);
                var root = dialog.rootVisualElement;
                root.style.paddingLeft = root.style.paddingRight = 14;
                root.style.paddingTop = root.style.paddingBottom = 12;
                var body = new ScrollView(ScrollViewMode.Vertical);
                body.style.minHeight = 0;
                body.style.flexGrow = 1;
                root.Add(body);
                // パッケージ名とパスに含まれるタグは装飾として解釈しない。
                var heading = new Label(question) { enableRichText = false };
                // Unity 2022.3では見出しを太字にすると、本文でも同じ日本語の文字だけが太くなる。
                heading.style.unityFontStyleAndWeight = FontStyle.Normal;
                heading.style.fontSize = headingSize;
                heading.style.whiteSpace = WhiteSpace.Normal;
                heading.style.marginBottom = 12;
                body.Add(heading);
                body.Add(new Label(message) { enableRichText = false, style = { whiteSpace = WhiteSpace.Normal } });

                var buttons = new VisualElement();
                buttons.style.flexDirection = FlexDirection.Row;
                buttons.style.justifyContent = Justify.FlexEnd;
                buttons.style.marginTop = 10;
                buttons.style.flexShrink = 0;
                root.Add(buttons);
                var accepted = false;
                var cancel = new Button(dialog.Close) { text = "キャンセル" };
                var confirm = new Button(() => { accepted = true; dialog.Close(); }) { text = action };
                cancel.style.minWidth = confirm.style.minWidth = 108;
                cancel.style.height = confirm.style.height = 26;
                buttons.Add(cancel);
                buttons.Add(confirm);
                root.RegisterCallback<KeyDownEvent>(e =>
                {
                    if (e.keyCode != KeyCode.Escape) return;
                    e.StopPropagation();
                    dialog.Close();
                }, TrickleDown.TrickleDown);
                cancel.schedule.Execute(() => cancel.Focus());
                dialog.ShowModalUtility();
                return accepted;
            }
        }
    }
}
