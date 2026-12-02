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
    public class ImportGuardWindow : EditorWindow
    {
        const int CollapsedFileCount = 8;

        readonly Dictionary<string, (bool Clean, string Text)> scanResults = new Dictionary<string, (bool Clean, string Text)>();
        readonly HashSet<string> expanded = new HashSet<string>();
        List<ImportGuard.Batch> batches = new List<ImportGuard.Batch>();
        List<ImportGuard.ApprovedEntry> approved = new List<ImportGuard.ApprovedEntry>();
        bool showApproved;
        Vector2 scroll;
        Vector2 approvedScroll;

        [MenuItem("Tools/パッケージの隔離")]
        public static void Open()
        {
            var w = GetWindow<ImportGuardWindow>("パッケージの隔離");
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
            Repaint();
        }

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
                EditorGUILayout.HelpBox("プロジェクトの外を指していたので読み込まずに捨てた項目があります（ふつうのパッケージには入っていません）。\n" + string.Join("\n", batch.Rejected), MessageType.Warning);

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

            var hasScan = scanResults.TryGetValue(batch.Dir, out var scan);
            // 検出なし以外（検出・検査エラー・起動失敗）はすべて赤で目立たせる
            if (hasScan) EditorGUILayout.HelpBox(scan.Text, scan.Clean ? MessageType.None : MessageType.Error);

            // 確かめる操作を左、決める操作を右に分けて、追加と削除を押し間違えないようにする
            using (new EditorGUILayout.HorizontalScope())
            {
                // ファイルを渡すとfilesの中を開いた状態になる（フォルダを渡すとその親が開く）
                if (GUILayout.Button("フォルダを開く"))
                    EditorUtility.RevealInFinder(batch.Files.Count > 0 ? batch.StoredPath(batch.Files[0]) : batch.Dir);
                if (GUILayout.Button(new GUIContent("相談用に一覧をコピー", "保留先とファイルの一覧、失敗の記録をコピーします。ファイルの中身は入りません。")))
                {
                    EditorGUIUtility.systemCopyBuffer = ImportGuard.ClipboardText(batch, hasScan ? scan.Text : null);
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
                if (!ConfirmAdd(batch, plan, scan)) return;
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
            var parts = new List<string>();
            if (cs > 0) parts.Add($"C#スクリプト{cs}件");
            if (dll > 0) parts.Add($"DLL{dll}件（中身は直接読めません）");
            if (inside.Count - cs - dll > 0) parts.Add($"コンパイルの設定ファイル{inside.Count - cs - dll}件");
            if (outside > 0) parts.Add($"Assetsの外{outside}件（ふつうのパッケージには入っていません）");
            return string.Join(" / ", parts);
        }

        static bool ConfirmAdd(ImportGuard.Batch batch, List<ImportGuard.AddItem> plan, (bool Clean, string Text)? scan)
        {
            var changed = plan.Where(p => p.Overwrite && !p.Same).Select(p => p.Dest).ToList();
            var same = plan.Count(p => p.Same);
            var added = plan.Count(p => !p.Overwrite);
            var outside = plan.Where(p => !p.Dest.StartsWith("Assets/", StringComparison.Ordinal)).Select(p => p.Dest).ToList();
            var msg = new StringBuilder();
            if (scan.HasValue && !scan.Value.Clean) msg.Append("注意: Defenderの検査で脅威が見つかったか、エラーが起きています。\n\n");
            if (batch.Failed.Count > 0 || batch.Rejected.Count > 0) msg.Append("注意: このパッケージには保留に失敗した項目か、プロジェクトの外を指す項目がありました。\n\n");
            msg.Append($"「{batch.PackageName}」の{plan.Count}件をプロジェクトに追加します。\n新規{added}件 / 中身が変わる上書き{changed.Count}件 / 同じ中身（変化なし）{same}件\n");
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
