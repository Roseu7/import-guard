using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Roseu7.ImportGuard
{
    public class ImportGuardWindow : EditorWindow
    {
        const int CollapsedFileCount = 8;

        readonly Dictionary<string, (bool Clean, string Text)> scanResults = new Dictionary<string, (bool Clean, string Text)>();
        readonly HashSet<string> expanded = new HashSet<string>();
        readonly Dictionary<string, (string Stamp, Task<Inspection> Task)> inspections = new Dictionary<string, (string, Task<Inspection>)>();
        bool inspecting;
        List<ImportGuard.Batch> batches = new List<ImportGuard.Batch>();
        List<ImportGuard.ApprovedEntry> approved = new List<ImportGuard.ApprovedEntry>();
        bool showApproved;
        Vector2 scroll;
        Vector2 approvedScroll;

        [MenuItem("Tools/パッケージの保留")]
        public static void Open()
        {
            var w = GetWindow<ImportGuardWindow>("パッケージの保留");
            w.minSize = new Vector2(600, 360);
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

        void Inspect(ImportGuard.Batch batch, bool again)
        {
            if (batch.Files.Count == 0) return;
            // 前に出るたびに読み直すので、保留したファイルが変わっていなければ前の結果をそのまま使う
            string Stamp(string path)
            {
                var file = new FileInfo(path);
                return file.Exists ? $"{file.Length} {file.LastWriteTimeUtc.Ticks}" : "-";
            }
            var stamp = batch.Files.Count + "\n" + string.Join("\n", batch.Files.Take(Inspection.MaxFiles).Select(rel =>
            {
                var path = batch.StoredPath(rel);
                return $"{rel}\n{path}\n{Stamp(path)} {Stamp(path + ".meta")}";
            }));
            if (inspections.TryGetValue(batch.Dir, out var before))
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
            if (batches.Count == 0)
            {
                EditorGUILayout.HelpBox(
                    "保護は有効です。.unitypackageの読み込みで入ってくるスクリプト・DLLやAssetsの外へ書き込むファイルは、コンパイルの前に自動で保留します。\n" +
                    "VCCで入れるパッケージと自分で作ったスクリプトは対象外です。プロジェクトにあるものや前に追加したものと同じ中身だけなら保留せずに通します。\n" +
                    "いま保留しているものはありません。",
                    MessageType.Info);
                DrawApproved();
                return;
            }

            EditorGUILayout.HelpBox(
                "安全のため読み込みを保留しています。ふつうのギミックやシェーダーでもスクリプトが入っていれば保留します。" +
                "配布元を思い出し、必要なら中身を確かめてから「追加」か「削除」を選んでください。このウィンドウを閉じても保留は続きます。\n" +
                "追加するまでプレハブがMissing Scriptになったり、マテリアル専用の設定画面が出なかったりします。Missing Scriptのコンポーネントは消さずに残してください。" +
                "Unityのインポート画面の一覧に出ていたものもここで保留しています。",
                MessageType.Info);

            scroll = EditorGUILayout.BeginScrollView(scroll);
            foreach (var batch in batches)
                DrawBatch(batch);
            EditorGUILayout.EndScrollView();
            DrawApproved();
        }

        // 覚えている中身を確かめて、間違えて追加したものを忘れさせる
        void DrawApproved()
        {
            showApproved = EditorGUILayout.Foldout(showApproved, $"前に追加して覚えている中身（{approved.Count}件）", true);
            if (!showApproved) return;
            using var _ = new EditorGUILayout.VerticalScope(EditorStyles.helpBox);
            if (approved.Count == 0)
            {
                EditorGUILayout.LabelField("まだありません。「追加」したファイルの中身を覚えます。", EditorStyles.wordWrappedMiniLabel);
                return;
            }
            EditorGUILayout.LabelField(
                "同じ中身が来たら、このパソコンのほかのプロジェクトでも保留せずに通します。忘れると次からは保留します（プロジェクトに同じ中身があるときは通します）。忘れてもプロジェクトに入ったファイルは消えません。",
                EditorStyles.wordWrappedMiniLabel);
            // MaxHeightだけだと枠が余白まで広がり、「すべて忘れる」が一覧から離れるので、件数ぶんの高さに固定する
            approvedScroll = EditorGUILayout.BeginScrollView(approvedScroll, GUILayout.Height(Mathf.Min(approved.Count * (EditorGUIUtility.singleLineHeight + 4), 160)));
            foreach (var e in approved.ToList())
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField(new GUIContent($"{e.file}　（{e.package}、{e.added}）", e.hash), EditorStyles.miniLabel);
                    if (GUILayout.Button("忘れる", EditorStyles.miniButton, GUILayout.Width(60)))
                    {
                        ImportGuard.ApprovedStore.Remove(e.hash);
                        Reload();
                        GUIUtility.ExitGUI();
                    }
                }
            }
            EditorGUILayout.EndScrollView();
            if (GUILayout.Button("すべて忘れる…", GUILayout.Width(120))
                && EditorUtility.DisplayDialog("すべて忘れる",
                    $"覚えている{approved.Count}件をすべて忘れます。次からは同じ中身でも保留します（プロジェクトに同じ中身があるときは通します）。\n忘れてもプロジェクトに入ったファイルは消えません。",
                    "忘れる", "やめる"))
            {
                ImportGuard.ApprovedStore.Clear();
                Reload();
                GUIUtility.ExitGUI();
            }
        }

        void DrawBatch(ImportGuard.Batch batch)
        {
            using var _ = new EditorGUILayout.VerticalScope(EditorStyles.helpBox);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField(batch.PackageName, EditorStyles.boldLabel);
                GUILayout.FlexibleSpace();
                GUILayout.Label(batch.Time.ToString("yyyy/MM/dd HH:mm"), EditorStyles.miniLabel);
            }

            if (batch.Broken != null) EditorGUILayout.HelpBox(batch.Broken, MessageType.Error);
            if (batch.Files.Count > 0)
            {
                var summary = Summary(batch.Files);
                var fresh = batch.Files.Count - batch.KnownReasons.Count;
                if (batch.KnownReasons.Count > 0)
                    summary += fresh > 0
                        ? $"\nうち同じ中身{batch.KnownReasons.Count}件、初めて{fresh}件（初めてのものを中心に確かめてください）"
                        : "\nすべて、プロジェクトにあるものか前に追加したものと同じ中身です";
                EditorGUILayout.LabelField(summary, EditorStyles.wordWrappedMiniLabel);
            }
            if (batch.Failed.Count > 0)
                EditorGUILayout.HelpBox("保留に失敗した項目があります。\n" + string.Join("\n", batch.Failed), MessageType.Error);
            if (batch.Rejected.Count > 0)
                EditorGUILayout.HelpBox(string.Join("\n", batch.Rejected.Select(ImportGuard.RejectionText)), MessageType.Warning);

            var isExpanded = expanded.Contains(batch.Dir);
            // 初めてのものを先に並べて、確かめるべきものが折りたたみに隠れないようにする
            var ordered = batch.Files.OrderBy(f => batch.KnownReasons.ContainsKey(f)).ToList();
            foreach (var rel in isExpanded ? ordered : ordered.Take(CollapsedFileCount))
            {
                var label = batch.KnownReasons.TryGetValue(rel, out var reason) ? $"{rel}　（{reason}）" : rel;
                EditorGUILayout.SelectableLabel(label, GUILayout.Height(EditorGUIUtility.singleLineHeight));
            }
            if (batch.Files.Count > CollapsedFileCount && GUILayout.Button(isExpanded ? "たたむ" : $"ほか{batch.Files.Count - CollapsedFileCount}件を表示", EditorStyles.miniButton, GUILayout.Width(140)))
            {
                if (!expanded.Remove(batch.Dir)) expanded.Add(batch.Dir);
            }

            DrawInspection(batch);

            var hasScan = scanResults.TryGetValue(batch.Dir, out var scan);
            // 検出なし以外（検出・検査エラー・起動失敗）はすべて赤で目立たせる
            if (hasScan) EditorGUILayout.HelpBox(scan.Text, scan.Clean ? MessageType.None : MessageType.Error);

            // 確かめる操作を左、決める操作を右に分けて、追加と削除を押し間違えないようにする
            using (new EditorGUILayout.HorizontalScope())
            {
                // ファイルを渡すとfilesの中を開いた状態になる（フォルダを渡すとその親が開く）
                if (GUILayout.Button("フォルダを開く"))
                    EditorUtility.RevealInFinder(batch.Files.Count > 0 ? batch.StoredPath(batch.Files[0]) : batch.Dir);
                if (GUILayout.Button(new GUIContent("相談用に一覧をコピー", "保留先とファイルの一覧、調べた結果、失敗の記録をコピーします。ファイルの中身は入りません。")))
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
                if (GUILayout.Button(batch.Files.Count > 0 ? "削除…" : "この記録を削除…") && ConfirmDiscard(batch))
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
                    GUIUtility.ExitGUI();
                }
                using (new EditorGUI.DisabledScope(batch.Files.Count == 0))
                {
                    if (GUILayout.Button($"{batch.Files.Count}件をプロジェクトに追加…"))
                        TryAdd(batch, hasScan ? scan : ((bool, string)?)null);
                }
            }
        }

        void DrawInspection(ImportGuard.Batch batch)
        {
            if (!inspections.TryGetValue(batch.Dir, out var inspection)) return;
            if (!inspection.Task.IsCompleted)
            {
                EditorGUILayout.LabelField("中身を調べています…（待たずに操作できます）", EditorStyles.miniLabel);
                return;
            }
            var result = Result(batch);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField(new GUIContent("調べて分かったこと", "コードを実行せずに読んだ結果です。良し悪しは判定しません。"), EditorStyles.boldLabel);
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("調べ直す", EditorStyles.miniButton, GUILayout.Width(70))) Inspect(batch, true);
            }
            if (result == null)
            {
                EditorGUILayout.HelpBox($"調べられませんでした（{inspection.Task.Exception?.GetBaseException().Message ?? "中断しました"}）。", MessageType.Error);
                return;
            }

            var attention = result.Attention.ToList();
            if (attention.Count == 0 && result.Unread.Count > 0)
                EditorGUILayout.HelpBox("読めなかった部分があります。追加する前に下の一覧を確認してください。", MessageType.Warning);
            else if (attention.Count == 0)
                EditorGUILayout.LabelField("先に知らせたい処理は見つかりませんでした。見落としもあるので、安全という意味ではありません。", EditorStyles.wordWrappedMiniLabel);
            else
            {
                EditorGUILayout.LabelField("先に確かめてほしいところ（ふつうのツールでも使うことがあります）", EditorStyles.wordWrappedMiniLabel);
                DrawFindings(batch, attention, "warn");
            }
            if (result.Unread.Count > 0 && Foldout(batch, "unread", $"読めなかったところ（{result.Unread.Count}件）"))
                foreach (var u in result.Unread) EditorGUILayout.LabelField(u, EditorStyles.wordWrappedMiniLabel);
            var others = result.Findings.Where(f => !f.Attention).ToList();
            if (others.Count > 0 && Foldout(batch, "others", $"ほかに使っている機能（{others.Select(f => f.Hit.kind).Distinct().Count()}種類）"))
                DrawFindings(batch, others, "other");
        }

        bool Foldout(ImportGuard.Batch batch, string key, string label)
        {
            key = batch.Dir + "\n" + key;
            var open = expanded.Contains(key);
            var now = EditorGUILayout.Foldout(open, new GUIContent(label, label), true);
            if (now && !open) expanded.Add(key);
            if (!now && open) expanded.Remove(key);
            return now;
        }

        void DrawFindings(ImportGuard.Batch batch, List<CodeFinding> findings, string group)
        {
            using var _ = new EditorGUI.IndentLevelScope();
            foreach (var kind in findings.GroupBy(f => (Kind: f.Hit.kind, When: f.Hit.kind == CodeKind.Host ? CodeTrigger.Unknown : f.Trigger)))
            {
                if (!Foldout(batch, group + kind.Key, Inspection.Summary(kind.Key.Kind, kind))) continue;
                foreach (var f in kind.Take(50))
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        EditorGUILayout.LabelField(Inspection.Describe(f), EditorStyles.wordWrappedMiniLabel);
                        // DLLは開いても読めないので、行番号のあるスクリプトだけ
                        if (f.Hit.line > 0 && GUILayout.Button("開く", EditorStyles.miniButton, GUILayout.Width(40)))
                            InternalEditorUtility.OpenFileAtLineExternal(batch.StoredPath(f.File), f.Hit.line);
                    }
                if (kind.Count() > 50) EditorGUILayout.LabelField($"ほか{kind.Count() - 50}件", EditorStyles.miniLabel);
            }
        }

        static bool ConfirmDiscard(ImportGuard.Batch batch) =>
            EditorUtility.DisplayDialog("削除",
                batch.Files.Count > 0
                    ? $"「{batch.PackageName}」で保留した{batch.Files.Count}件を削除します。元には戻せません。\n元の.unitypackageとすでに読み込んだプレハブなどの素材は残ります。必要になったらもう一度読み込んでください。"
                    : $"「{batch.PackageName}」の記録を削除します。",
                "削除する", "やめる");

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
            GUIUtility.ExitGUI();
        }

        static string Summary(List<string> files)
        {
            var outside = files.Count(f => !f.StartsWith("Assets/", StringComparison.Ordinal));
            var inside = files.Where(f => f.StartsWith("Assets/", StringComparison.Ordinal)).ToList();
            var cs = inside.Count(f => f.TrimEnd('.', ' ').EndsWith(".cs", StringComparison.OrdinalIgnoreCase));
            var dll = inside.Count(f => f.TrimEnd('.', ' ').EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
            var winmd = inside.Count(f => f.TrimEnd('.', ' ').EndsWith(".winmd", StringComparison.OrdinalIgnoreCase));
            var native = inside.Count(f => f.TrimEnd('.', ' ').EndsWith(".dylib", StringComparison.OrdinalIgnoreCase)
                                           || f.TrimEnd('.', ' ').EndsWith(".so", StringComparison.OrdinalIgnoreCase));
            var parts = new List<string>();
            if (cs > 0) parts.Add($"C#スクリプト{cs}件");
            if (dll > 0) parts.Add($"DLL{dll}件");
            if (winmd > 0) parts.Add($"WinMDファイル{winmd}件");
            if (native > 0) parts.Add($"ネイティブプラグイン{native}件（.dylib / .so）");
            var byGuid = inside.Count(f => !ImportGuard.IsTarget(f));
            var settings = inside.Count - cs - dll - winmd - native - byGuid;
            if (settings > 0) parts.Add($"コンパイルの設定ファイル{settings}件");
            if (byGuid > 0) parts.Add($"既存の保留対象とGUIDが一致するファイル{byGuid}件");
            if (outside > 0) parts.Add($"Assetsの外{outside}件（ふつうのパッケージには入っていません）");
            return string.Join(" / ", parts);
        }

        static bool ConfirmAdd(ImportGuard.Batch batch, List<ImportGuard.AddItem> plan, Inspection inspection, (bool Clean, string Text)? scan)
        {
            var changed = plan.Where(p => p.Overwrite && !p.Same).Select(p => p.Dest).ToList();
            var same = plan.Count(p => p.Same);
            var added = plan.Count(p => !p.Overwrite);
            var outside = plan.Where(p => !p.Dest.StartsWith("Assets/", StringComparison.Ordinal)).Select(p => p.Dest).ToList();
            var msg = new StringBuilder();
            if (scan.HasValue && !scan.Value.Clean) msg.Append("注意: Defenderの検査で脅威が見つかったか、エラーが起きています。\n\n");
            if (batch.Failed.Count > 0 || batch.Rejected.Count > 0) msg.Append("注意: 保留に失敗した項目か、読み込みから除外した項目があります。\n\n");
            msg.Append($"「{batch.PackageName}」の{plan.Count}件をプロジェクトに追加します。\n新規{added}件 / 中身が変わる上書き{changed.Count}件 / 同じ中身（変化なし）{same}件\n");
            if (inspection == null) msg.Append("\n注意: この中身の解析結果を取得できていません。\n");
            else if (!inspection.Covers(plan)) msg.Append("\n注意: 未検査のファイルか、検査時と中身が異なるファイルがあります。\n");
            else
            {
                if (inspection.Unread.Count > 0) msg.Append($"\n注意: 読めなかったところが{inspection.Unread.Count}件あります。\n");
                if (inspection.Attention.Any()) msg.Append("\n先に確かめてほしいところ:\n").Append(List(inspection.Attention.GroupBy(f => f.Hit.kind).Select(g => Inspection.Summary(g.Key, g)).ToList()));
            }
            if (changed.Count > 0) msg.Append("\n中身が変わるファイル:\n").Append(List(changed));
            if (outside.Count > 0) msg.Append("\nAssetsの外（パッケージの設定など）へ書き込むファイル:\n").Append(List(outside));
            msg.Append("\nUnityのインポート画面でチェックを外したものも、ここにあれば追加されます。");
            msg.Append("\n追加するとUnityで動くようになり、エディタ拡張ならすぐに実行されます。信頼できる配布元のものだけを追加してください。");
            // Assetsの外は覚えずに毎回保留する（ImportGuard.KnownReason）ので、覚えると言わない
            if (outside.Count < plan.Count)
                msg.Append(outside.Count > 0
                    ? "\nAssetsの中に追加した中身は自動で覚えます。次からは、このパソコンのほかのプロジェクトでも同じ中身なら保留せずに通します。Assetsの外のファイルは次も保留します。"
                    : "\n追加した中身は自動で覚えます。次からは、このパソコンのほかのプロジェクトでも同じ中身なら保留せずに通します。");
            return EditorUtility.DisplayDialog("プロジェクトに追加", msg.ToString(), "追加する", "やめる");
        }

        static string List(List<string> paths) =>
            string.Join("\n", paths.Take(6).Select(p => "・" + p)) + (paths.Count > 6 ? $"\n…ほか{paths.Count - 6}件\n" : "\n");
    }
}
