using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Roseu7.ImportGuard
{
    // CodeWriteまでは、追加した直後に自動で動くなら先頭に出す種類。並び順がそのまま表示順になる
    public enum CodeKind
    {
        Hidden, Guard, Credentials, SuspiciousHost, Startup, DynamicCode, Process, Network, Install, Registry, CodeWrite,
        CompilerSettings, NativeCode, Patch, Delete, Identity, PersonalFolder, FileWrite, Reflection, OpenUrl, Host,
    }

    /// <summary>そのコードが動くきっかけ。小さいほど早く、人の操作なしに動く</summary>
    public enum CodeTrigger { OnAdd, OnEdit, OnBuild, OnPlay, OnOperation, Unknown }

    [Serializable]
    public class CodeHit
    {
        public string unqualifiedType;
        public CodeKind kind;
        public string what;
        public int line;
        /// <summary>ふつうのツールではあまり使わず、動くきっかけにかかわらず確かめてほしいもの</summary>
        public bool strong;
        /// <summary>追加時に自動で動く場合に限り、呼び出し先の確認を促す。</summary>
        public bool reviewOnAdd;
        /// <summary>書き出し先が文字列でそのまま書かれているときの値</summary>
        [NonSerialized] internal string target;
    }

    [Serializable]
    public class ReceiverUse
    {
        public string owner, source, method;
        public int line;
        public bool element;
    }

    [Serializable]
    public class CodeMember
    {
        public string valueName, valueType;
        public bool element, qualified;
        /// <summary>別ファイルの宣言が揃ってから型を確認する呼び出し</summary>
        public List<ReceiverUse> receivers;
        public string type;
        public string name;
        public List<string> attributes = new List<string>();
        /// <summary>拡張メソッドは、どの型の値からでも呼べる</summary>
        public bool extension;
        /// <summary>中で触れている名前。「メンバー」「左側の名前.メンバー」「変数の型:メンバー」のほか、「"文字列で渡した名前」「@読み込むアセットの型」</summary>
        public List<string> refs = new List<string>();
        public List<CodeHit> hits = new List<CodeHit>();
        /// <summary>呼び出し元をたどり終えている。DLLはファイルの中で完結させるので、結果だけを持つ</summary>
        public bool resolved;
        public CodeTrigger trigger = CodeTrigger.Unknown;
        /// <summary>DLLの中での行番号</summary>
        [NonSerialized] internal int index;
        public string route;
    }

    /// <summary>DLLの中で、検出のあるメソッドか、ほかのファイルを呼ぶメソッドに届くメソッド</summary>
    [Serializable]
    public class CodeLink
    {
        public string type, name;
        public bool extension;
        /// <summary>呼び出し先。FileReport.linksの中の位置</summary>
        public List<int> to = new List<int>();
        /// <summary>検出そのもの。FileReport.membersの中の位置で、なければ-1</summary>
        public int member = -1;
        /// <summary>このDLLの外を指す名前。書き方はCodeMember.refsと同じ</summary>
        public List<string> refs = new List<string>();
        /// <summary>DLLの中だけを見たときの、いちばん早いきっかけ</summary>
        public CodeTrigger trigger = CodeTrigger.Unknown;
    }

    [Serializable]
    public class CodeType
    {
        public string name;
        public string outer;
        public List<string> bases = new List<string>();
        public List<string> attributes = new List<string>();
    }

    sealed class InspectionLimitException : Exception
    {
        public InspectionLimitException(string reason) : base(reason + "が解析の上限を超えました") { }
    }

    /// <summary>1ファイル分の解析結果。本体と.metaだけで決まるので、中身をキーに保存して使い回せる</summary>
    [Serializable]
    public class FileReport
    {
        public List<CodeType> types = new List<CodeType>();
        public List<string> imports = new List<string>();
        public List<CodeMember> members = new List<CodeMember>();
        public List<CodeLink> links = new List<CodeLink>();
        /// <summary>標準のDLLと同じ形の名前か。標準のDLLへの呼び出しは記録しないので、その名前のDLLは呼ばれているか分からない</summary>
        public bool standardName;
        /// <summary>読み取れなかった範囲</summary>
        public List<string> unread = new List<string>();
        /// <summary>途中で打ち切ったか。呼び出し元を読み落としているかもしれないので、分からないタイミングを「すぐには動かない」とみなせない</summary>
        public bool incomplete;
        /// <summary>時間切れはパソコンの混み具合でも起きるので、この結果は使い回さない</summary>
        [NonSerialized] public bool timedOut;
        [NonSerialized] int timeouts;

        /// <summary>メモリを使い切らないよう、呼び出し関係を捨てて検出だけを残す</summary>
        internal void KeepHitsOnly()
        {
            types.Clear();
            links.Clear();
            members = members.Where(m => m.hits.Count > 0).OrderByDescending(m => m.hits.Any(h => h.strong)).Take(1000).ToList();
            foreach (var member in members) { member.refs.Clear(); member.receivers = null; }
            Stop("解析結果の総量が上限を超えたので、呼び出し関係は追っていません");
        }

        internal void Stop(string reason)
        {
            incomplete = true;
            if (!unread.Contains(reason)) unread.Add(reason);
        }

        /// <summary>処理が途中で止まっても、そこまでの結果を残して続ける</summary>
        internal void Attempt(Action action)
        {
            try { action(); }
            catch (InspectionLimitException e) { Stop(e.Message); }
            catch (RegexMatchTimeoutException) { TimeOut(); }
            catch (Exception e)
            {
                // 壊れたファイルや解析よけの細工を「何もなかった」と見せない
                Stop($"途中までしか読めませんでした（{e.GetType().Name}）");
            }
        }

        void TimeOut()
        {
            timedOut = true;
            timeouts++;
            Stop("文字列の照合が時間切れになりました");
        }

        /// <summary>文字列の照合結果を加える。時間切れは何度も待たず、残りの文字列の照合だけを諦める</summary>
        internal void Collect(List<CodeHit> hits, IEnumerable<CodeHit> matches)
        {
            if (timeouts >= 3) return;
            try { foreach (var hit in matches) hits.Add(hit); }
            catch (RegexMatchTimeoutException) { TimeOut(); }
        }

        internal void Add(CodeHit hit, CodeTrigger trigger = CodeTrigger.Unknown)
        {
            if (members.Count >= 50000) throw new InspectionLimitException("検出件数");
            members.Add(new CodeMember { type = "", name = "", resolved = true, trigger = trigger, hits = { hit } });
        }
    }

    public sealed class CodeFinding
    {
        public string File;
        public string Where;
        public CodeHit Hit;
        public CodeTrigger Trigger;
        /// <summary>自動で呼ばれる入口からここまでの経路</summary>
        public string Route;
        public bool Attention;
        /// <summary>同じ名前のメソッドが多くて呼び出し元を絞れず、すぐ動くかもしれない</summary>
        public bool Ambiguous;
    }

    /// <summary>
    /// 保留したファイルを実行も読み込みもせずに読み、何をするコードかと、いつ動くかを調べる。良し悪しは決めない。
    /// 別スレッドから呼ぶので、UnityのAPIは使わない。
    /// </summary>
    public static class CodeInspector
    {
        // 規則や結果の形を変えたら上げる。保存済みの古い結果を使い回さないようにするため
        public const int Version = 14;
        internal const int MaxBytes = 128 * 1024 * 1024;
        // 字句に分けると元の100倍ほどのメモリを使うので、並列で読んでもUnityごと落ちない大きさまでにする
        internal const int MaxTextBytes = 4 * 1024 * 1024;

        internal static int InputLimit(string path)
        {
            var ext = Path.GetExtension(path.TrimEnd('.', ' ')).ToLowerInvariant();
            return ext == ".cs" || ext == ".rsp" || ext == ".json" || ext == ".meta" ? MaxTextBytes : MaxBytes;
        }

        public static FileReport InspectFile(string path, byte[] bytes, byte[] meta)
        {
            var report = new FileReport();
            var name = path.TrimEnd('.', ' ');
            bool Is(string ext) => name.EndsWith(ext, StringComparison.OrdinalIgnoreCase);
            if (!Is(".dll") && !Is(".winmd") && AssemblyReader.IsPe(bytes))
            {
                report.Add(new CodeHit { kind = CodeKind.Hidden, what = "拡張子と違って中身が実行ファイル", strong = true });
                return report;
            }
            if (bytes.Length > InputLimit(name))
            {
                report.Stop("大きすぎるので読んでいません");
                return report;
            }
            report.Attempt(() =>
            {
                if (Is(".cs")) ScriptReader.Read(bytes, report);
                else if (Is(".dll") || Is(".winmd")) AssemblyReader.Read(bytes, report);
                else if (Is(".so") || Is(".dylib")) report.unread.Add("ネイティブコードなので中身を読めません");
                else if (Is(".rsp")) InspectRsp(Decode(bytes), report);
                else if (Is(".json")) InspectJson(Decode(bytes), report);
                else if (!Is(".asmdef") && !Is(".asmref") && !Is(".meta")) report.unread.Add("調べる対象ではない種類のファイルです");
            });
            // DLLの.metaのラベルは、コンパイラへ渡して動かすかどうかを決める。DLLを読み切れなくても見る
            report.Attempt(() =>
            {
                if (Is(".dll") && meta?.Length > MaxTextBytes) throw new InspectionLimitException(".metaのサイズ");
                if (Is(".dll") && meta != null && CodeRules.AnalyzerLabel.IsMatch(Encoding.UTF8.GetString(meta)))
                    report.Add(new CodeHit { kind = CodeKind.CompilerSettings, what = "コンパイルのたびに動くDLL（RoslynAnalyzer）", strong = true }, CodeTrigger.OnAdd);
            });
            return report;
        }

        internal static string Decode(byte[] bytes) => DecodeText(bytes, out _, out _);

        static readonly Encoding TextEncoding = new UTF8Encoding(false);

        internal static string DecodeText(byte[] bytes, out bool ascii, out bool direct)
        {
            var start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            // 最後の文字が途中で切れている可能性があれば、全体を走査せず従来の読み方に任せる。
            if (start == bytes.Length || bytes[bytes.Length - 1] < 128)
            {
                var high = FirstHighByte(bytes, start);
                direct = true;
                ascii = high == bytes.Length;
                if (ascii) return Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
                // ASCIIで終わると最後に処理中のバイトが残らない。途中の不正な符号列は
                // StreamReaderと同じ置換文字になる。UTF-8以外のBOMは下で判定する。
                // 非ASCII部分が長いときは、GetStringの2回の走査より分割して読む方が速かった。
                if ((bytes.Length <= 32 * 1024 || high >= bytes.Length - 1024) && bytes[high] >= 0xC2 && bytes[high] <= 0xF4)
                    return TextEncoding.GetString(bytes, start, bytes.Length - start);
            }
            ascii = direct = false;
            using var reader = new StreamReader(new MemoryStream(bytes), TextEncoding, true);
            return reader.ReadToEnd();
        }

        // BOMを除き全バイトがASCIIなら、方向制御文字もない。このときは配列長を返す。
        static int FirstHighByte(byte[] bytes, int start)
        {
            while (start < bytes.Length && (start & 7) != 0)
            {
                if (bytes[start] >= 128) return start;
                start++;
            }
            var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(bytes.AsSpan(start));
            foreach (var word in words)
            {
                if ((word & 0x8080808080808080UL) != 0) break;
                start += 8;
            }
            for (; start < bytes.Length; start++)
                if (bytes[start] >= 128) return start;
            return bytes.Length;
        }

        static void InspectRsp(string text, FileReport report)
        {
            for (var m = CodeRules.CompilerOption.Match(text); m.Success; m = m.NextMatch())
            {
                var option = m.Groups["option"].Value.ToLowerInvariant();
                if (option.Length == 0) continue;
                var value = m.Groups["value"].Value;
                var what = option switch
                {
                    "@" => $"別の応答ファイルを読み込む（{value}）",
                    "unsafe" or "unsafe+" => "unsafeコードを許可する",
                    "unsafe-" => "unsafeコードを禁止する",
                    "define" or "d" => $"条件付きコンパイルのシンボルを定義する（{value}）",
                    _ => $"コンパイラに{value}を渡す",
                };
                report.Add(new CodeHit { kind = CodeKind.CompilerSettings, what = what, strong = option is "@" or "a" or "analyzer" }, CodeTrigger.OnAdd);
            }
        }

        static void InspectJson(string text, FileReport report)
        {
            if (CodeRules.ScopedRegistries.IsMatch(text))
                report.Add(new CodeHit { kind = CodeKind.Install, what = "独自の配布元（scopedRegistries）を追加", strong = true }, CodeTrigger.OnAdd);
            // 依存先に書かれたURLだけを見る。説明やライセンスのURLからは何も取りに行かない
            foreach (Match block in CodeRules.Dependencies.Matches(text))
            foreach (Match m in CodeRules.DependencyUrl.Matches(block.Groups[1].Value))
                report.Add(new CodeHit { kind = CodeKind.Install, what = "パッケージの取得先: " + m.Groups[1].Value, strong = true }, CodeTrigger.OnAdd);
        }

        /// <summary>ファイルごとの結果をつなぎ、パッケージ全体で呼び出し元をたどって、いつ動くかを決める</summary>
        /// <param name="incomplete">調べていないファイルがほかにあるか</param>
        public static List<CodeFinding> Combine(IEnumerable<(string File, FileReport Report)> files, bool incomplete = false)
        {
            var list = files.ToList();
            var graph = new CallGraph(list.SelectMany(f => f.Report.types), list.SelectMany(f => f.Report.members).Where(m => !m.resolved).ToList(),
                reports: list.Select(f => f.Report));
            if (graph.Stopped != null)
                foreach (var item in list.Where(f => f.Report.members.Any(m => !m.resolved)))
                    item.Report.Stop(graph.Stopped + "。実行タイミングは確かではありません");
            // 読めなかったスクリプトから呼ばれているかもしれないので、1つでも途中なら全部のスクリプトのタイミングを疑う
            incomplete |= graph.Stopped != null || list.Any(f => f.Report.incomplete && f.File.TrimEnd('.', ' ').EndsWith(".cs", StringComparison.OrdinalIgnoreCase));
            var findings = new List<CodeFinding>();
            var linked = new LinkedCalls(list.Select(f => f.Report).Where(r => r.links?.Count > 0).ToList(), graph).Result;
            // 別ファイルの宣言は、ファイル単位のキャッシュを変更せずに照合する。
            var values = list.SelectMany(f => f.Report.members).Where(m => !string.IsNullOrEmpty(m.valueType))
                .GroupBy(m => (m.type, m.valueName, m.element, m.valueType, m.qualified)).Select(g => g.First())
                .ToLookup(m => (m.type, m.valueName, m.element));
            IEnumerable<CodeHit> Hits(CodeMember m)
            {
                foreach (var hit in m.hits)
                    if (string.IsNullOrEmpty(hit.unqualifiedType) || !graph.LocalType(m.type, hit.unqualifiedType)) yield return hit;
                if (m.receivers == null) yield break;
                foreach (var use in m.receivers)
                {
                    var owner = graph.TypeKey(m.type, use.owner);
                    foreach (var value in values[(owner, use.source, use.element)])
                    {
                        var dot = value.valueType.LastIndexOf('.');
                        if (dot < 0) continue;
                        var type = value.valueType.Substring(dot + 1);
                        if (!value.qualified && graph.LocalType(value.type, type)) continue;
                        var api = CodeRules.Find(value.valueType.Substring(0, dot), type, use.method);
                        if (api?.Members == null) continue;
                        yield return new CodeHit { kind = api.Kind, what = type + "." + use.method, line = use.line,
                            strong = api.AlwaysReview(use.method) };
                    }
                }
            }
            foreach (var (file, report) in list)
            foreach (var member in report.members.Where(m => m.hits.Count > 0 || m.receivers?.Count > 0))
            {
                var (trigger, route) = !member.resolved ? graph.Find(member) : linked.TryGetValue(member, out var call) ? call : (member.trigger, member.route);
                var uncertain = incomplete || member.resolved && (report.incomplete || report.standardName);
                IEnumerable<CodeHit> hits = member.resolved ? member.hits : Hits(member)
                    .GroupBy(h => (h.kind, h.what)).Select(g => g.FirstOrDefault(h => h.strong) ?? g.First());
                string location = null;
                foreach (var hit in hits)
                    findings.Add(new CodeFinding
                    {
                        File = file, Hit = hit, Trigger = trigger,
                        Route = string.IsNullOrEmpty(route) ? null : route, // JSONから戻すとnullが空文字になる
                        Where = location ??= string.IsNullOrEmpty(member.type) ? "" : CallGraph.Display(member),
                        Attention = hit.strong || (trigger == CodeTrigger.OnAdd || uncertain) && hit.kind <= CodeKind.CodeWrite
                            || trigger == CodeTrigger.OnAdd && hit.reviewOnAdd,
                        Ambiguous = trigger != CodeTrigger.OnAdd && hit.kind <= CodeKind.CodeWrite && graph.Ambiguous.Contains(member),
                    });
            }
            return findings.OrderByDescending(f => f.Attention).ThenBy(f => f.Hit.kind).ThenBy(f => f.Trigger).ToList();
        }

        public static string KindText(CodeKind kind) => kind switch
        {
            CodeKind.Hidden => "隠したプログラムやデータ",
            CodeKind.Guard => "Import Guardの記録・保留先へのアクセス",
            CodeKind.Credentials => "認証情報・保存先へのアクセス",
            CodeKind.SuspiciousHost => "外部送信・配布に使われる接続先",
            CodeKind.Startup => "スタートアップへの登録",
            CodeKind.DynamicCode => "コードの動的読み込み・生成",
            CodeKind.Process => "外部プログラムの起動・設定",
            CodeKind.Network => "ネットワーク通信",
            CodeKind.Install => "パッケージの追加",
            CodeKind.CompilerSettings => "コンパイル設定の変更",
            CodeKind.Registry => "レジストリの読み書き",
            CodeKind.CodeWrite => "コード・プラグイン・設定の書き込み",
            CodeKind.NativeCode => "ネイティブコードの呼び出し",
            CodeKind.Patch => "Unity・他ツールの動作変更",
            CodeKind.Delete => "ファイルの削除",
            CodeKind.Identity => "PC・ユーザーの識別情報の取得",
            CodeKind.PersonalFolder => "プロジェクト外のフォルダの参照",
            CodeKind.FileWrite => "ファイルの書き込み",
            CodeKind.Reflection => "リフレクション・動的呼び出し",
            CodeKind.OpenUrl => "ブラウザでURLを開く",
            _ => "コード内の接続先",
        };

        public static string TriggerText(CodeTrigger trigger) => trigger switch
        {
            CodeTrigger.OnAdd => "追加時に自動実行",
            CodeTrigger.OnEdit => "素材・シーンの読み込みや編集時",
            CodeTrigger.OnBuild => "ビルド・アップロード時",
            CodeTrigger.OnPlay => "再生中",
            CodeTrigger.OnOperation => "メニュー・画面の操作時",
            _ => "実行タイミング不明",
        };
    }

    /// <summary>
    /// ファイルごとに調べたDLLどうしや、DLLとスクリプトの間の呼び出しをつなぐ。
    /// つないだ先から届くスクリプトのきっかけは、呼び出しグラフの側を書き換える。
    /// </summary>
    sealed class LinkedCalls
    {
        /// <summary>DLLの中の検出が、つないだ結果いつ動くか</summary>
        public readonly Dictionary<CodeMember, (CodeTrigger Trigger, string Route)> Result = new Dictionary<CodeMember, (CodeTrigger, string)>();

        readonly CallGraph graph;
        readonly List<(FileReport Report, int Start, CodeLink Link)> nodes;
        readonly ILookup<(string, string), int> exact;
        readonly Dictionary<string, List<int>> byName;
        readonly HashSet<string> types;
        readonly List<int> loadable;
        static readonly List<int> None = new List<int>();

        public LinkedCalls(List<FileReport> reports, CallGraph graph)
        {
            this.graph = graph;
            if (reports.Count == 0 || !graph.Reached.Any() && !reports.Any(r => r.links.Any(l => l.trigger != CodeTrigger.Unknown))) return;
            nodes = new List<(FileReport, int, CodeLink)>(reports.Sum(r => r.links.Count));
            foreach (var report in reports)
            {
                var start = nodes.Count;
                foreach (var link in report.links) nodes.Add((report, start, link));
            }
            exact = Enumerable.Range(0, nodes.Count).ToLookup(i => (nodes[i].Link.type, nodes[i].Link.name));
            byName = new Dictionary<string, List<int>>();
            types = new HashSet<string>();
            loadable = new List<int>();
            for (var i = 0; i < nodes.Count; i++)
            {
                var link = nodes[i].Link;
                if (!byName.TryGetValue(link.name, out var matches)) byName[link.name] = matches = new List<int>();
                matches.Add(i);
                types.Add(link.type);
                if (link.trigger == CodeTrigger.OnEdit && CallGraph.LoadedCalls.Contains(link.name)) loadable.Add(i);
            }
            try { Trace(); }
            catch (InspectionLimitException e)
            {
                foreach (var report in reports) report.Stop(e.Message + "。実行タイミングは確かではありません");
            }
        }

        void Trace()
        {
            // 経路の表示に使うメンバーは、実際に入口から届いたものだけ作る。
            var places = new CodeMember[nodes.Count];
            var followed = new HashSet<(string, string)>();
            var followedScripts = new HashSet<(string, string)>();
            var followedDlls = new HashSet<string>();
            var dlls = new Queue<int>();
            var scripts = new Queue<(CodeMember Member, bool Added)>();
            var roots = nodes.Select((n, i) => (n.Link.trigger, i)).Where(x => x.trigger != CodeTrigger.Unknown).ToLookup(x => x.trigger, x => x.i);
            var known = graph.Reached.ToLookup(r => r.Trigger, r => r.Member);
            // 早く動くきっかけから順に広げるので、最初に届いたきっかけがいちばん早い
            for (var trigger = CodeTrigger.OnAdd; trigger < CodeTrigger.Unknown; trigger++)
            {
                void Dll(int i, CodeMember from)
                {
                    graph.Visit();
                    if (places[i] != null) return;
                    var link = nodes[i].Link;
                    places[i] = new CodeMember { type = link.type, name = link.name };
                    graph.Reach(places[i], trigger, from);
                    dlls.Enqueue(i);
                }
                void Script(CodeMember m, CodeMember from)
                {
                    graph.Visit();
                    if (graph.Reach(m, trigger, from)) scripts.Enqueue((m, true));
                }
                foreach (var i in roots[trigger]) Dll(i, null);
                foreach (var m in known[trigger]) scripts.Enqueue((m, false));
                while (dlls.Count > 0 || scripts.Count > 0)
                {
                    if (dlls.Count > 0)
                    {
                        var i = dlls.Dequeue();
                        var (report, start, link) = nodes[i];
                        if (link.member >= 0 && trigger < report.members[link.member].trigger) Result[report.members[link.member]] = (trigger, graph.Find(places[i]).Item2);
                        foreach (var next in link.to) Dll(start + next, places[i]);
                        foreach (var reference in link.refs)
                        {
                            if (!followedDlls.Add(reference)) continue;
                            foreach (var to in FromDll(reference)) Dll(to, places[i]);
                            foreach (var to in graph.FromDll(reference)) Script(to, places[i]);
                        }
                        continue;
                    }
                    var (from, added) = scripts.Dequeue();
                    foreach (var reference in from.refs)
                    {
                        if (followed.Add((from.type, reference))) foreach (var to in FromScript(from, reference)) Dll(to, from);
                        // 呼び出しグラフがたどり終えたメンバーは、DLLへの呼び出しだけを見れば足りる
                        if (added && followedScripts.Add((from.type, reference))) foreach (var to in graph.Resolve(from, reference)) Script(to, from);
                    }
                }
            }
        }

        IEnumerable<int> Any(string name)
        {
            if (!byName.TryGetValue(name, out var found)) return None;
            graph.Visit(found.Count);
            return found.Select(i => nodes[i].Link.type).Distinct().Take(6).Count() > 5 ? None : found;
        }

        IEnumerable<int> Creation(IEnumerable<string> chain) =>
            chain.Where(types.Contains).SelectMany(t => new[] { ".ctor", ".cctor" }.Concat(CallGraph.Implicit).SelectMany(n => exact[(t, n)]));

        static string Last(string name) => name.Substring(name.LastIndexOf('.') + 1);

        IEnumerable<int> Named(string text) => Any(text).Concat(Creation(new[] { Last(text) }));

        IEnumerable<int> Loaded(string type, IEnumerable<string> chain)
        {
            if (type.Length > 0)
            {
                var found = chain.Where(types.Contains).SelectMany(t => CallGraph.LoadedCalls.SelectMany(n => exact[(t, n)])).ToList();
                if (found.Count > 0 || !CallGraph.AnyAsset(type)) return found;
            }
            graph.Visit(loadable.Count);
            return loadable;
        }

        IEnumerable<int> FromDll(string reference)
        {
            graph.Visit();
            if (reference[0] == '"') return Named(reference.Substring(1));
            if (reference[0] == '@') return Loaded(reference.Substring(1), new[] { Last(reference.Substring(1)) });
            var colon = reference.IndexOf(':');
            var type = Last(reference.Substring(0, colon));
            var name = reference.Substring(colon + 1);
            return name == ".ctor" ? Creation(new[] { type }) : exact[(type, name)].Concat(exact[(type, ".cctor")]);
        }

        IEnumerable<int> FromScript(CodeMember from, string reference)
        {
            graph.Visit();
            if (reference[0] == '"') return Named(reference.Substring(1));
            if (reference[0] == '@')
            {
                var type = reference.Substring(1);
                return graph.LocalType(from.type, type) ? Loaded(type, graph.Ancestors(graph.TypeKey(from.type, type))) : Loaded(type, new[] { Last(type) });
            }
            var dot = reference.IndexOf(':');
            var typed = dot > 0;
            if (dot < 0) dot = reference.LastIndexOf('.');
            if (dot < 0)
            {
                // 候補がなくても継承の探索量は消費する。
                var ancestors = graph.Ancestors(from.type);
                return byName.ContainsKey(reference) ? ancestors.SelectMany(t => exact[(t, reference)]) : None;
            }
            var left = reference.Substring(0, dot);
            var name = reference.Substring(dot + 1);
            var own = left == "this" || left == "base";
            var local = own || left.Length > 0 && graph.LocalType(from.type, left);
            IEnumerable<string> chain = own ? graph.Ancestors(from.type) : local ? graph.Ancestors(graph.TypeKey(from.type, left)) : new[] { Last(left) };
            if (name.Length > 0 && name[0] == '<') return CallGraph.Makers.Contains(name.Substring(1)) ? Creation(chain) : None;
            if (name == ".ctor") return Creation(chain);
            if (!byName.TryGetValue(name, out var sameName)) return None;
            List<int> found = null;
            foreach (var type in chain)
                foreach (var i in exact[(type, name)]) (found ??= new List<int>()).Add(i);
            if (found != null || name == ".cctor") return found ?? None;
            if (typed)
            {
                graph.Visit(sameName.Count);
                return sameName.Where(i => nodes[i].Link.extension);
            }
            // Tool.Instance.Run()や、型の分からない値からの呼び出し
            return left.Length == 0 || !char.IsUpper(left[0]) || left.Split('.').Any(types.Contains) ? Any(name) : None;
        }
    }

    /// <summary>自動で呼ばれる入口から呼び出しをたどる</summary>
    sealed class CallGraph
    {
        readonly Dictionary<string, List<CodeType>> types;
        readonly Dictionary<string, List<CodeMember>> byName;
        readonly Dictionary<(string, string), List<CodeMember>> byType;
        readonly Dictionary<string, HashSet<string>> derived = new Dictionary<string, HashSet<string>>();
        readonly Dictionary<string, string> unique = new Dictionary<string, string>();
        readonly Dictionary<string, List<string>> imports = new Dictionary<string, List<string>>();
        string Nearby(string context, string name)
        {
            if (!unique.ContainsKey(name) || string.IsNullOrEmpty(name)) return name;
            for (var depth = 0; depth < 102 && !string.IsNullOrEmpty(context); depth++)
            {
                var key = context + "." + name;
                if (types.ContainsKey(key)) return key;
                var dot = context.LastIndexOf('.');
                if (dot < 0) break;
                context = context.Substring(0, dot);
            }
            return name;
        }
        public bool LocalType(string context, string name) => types.ContainsKey(Nearby(context, name));
        public string TypeKey(string context, string name)
        {
            if (unique.TryGetValue(name, out var single) && single != null) return single;
            var key = Nearby(context, name);
            if (types.ContainsKey(key) || !unique.TryGetValue(name, out var only)) return key;
            if (imports.TryGetValue(context, out var namespaces))
            {
                foreach (var ns in namespaces)
                {
                    var candidate = ns + "." + name;
                    if (!types.ContainsKey(candidate)) continue;
                    if (only != null && only != candidate) return key;
                    only = candidate;
                }
            }
            return only ?? key;
        }
        readonly Dictionary<CodeMember, (CodeTrigger Trigger, CodeMember From)> reached = new Dictionary<CodeMember, (CodeTrigger, CodeMember)>();
        int work = 8000000;
        /// <summary>途中で打ち切った理由。最後までたどれたらnull</summary>
        public readonly string Stopped;
        public void Visit(int count = 1)
        {
            if ((work -= count) < 0) throw new InspectionLimitException("呼び出し・継承関係の探索量");
        }

        static Dictionary<TKey, List<T>> Index<T, TKey>(IEnumerable<T> values, Func<T, TKey> key)
        {
            var index = new Dictionary<TKey, List<T>>();
            foreach (var value in values)
            {
                var k = key(value);
                if (!index.TryGetValue(k, out var list)) index.Add(k, list = new List<T>(1));
                list.Add(value);
            }
            return index;
        }

        /// <param name="edges">呼び出し先。省くとrefsの名前で照合する</param>
        public CallGraph(IEnumerable<CodeType> allTypes, List<CodeMember> members, Func<CodeMember, IEnumerable<CodeMember>> edges = null,
            IEnumerable<FileReport> reports = null)
        {
            types = Index(allTypes, t => t.name);
            if (reports != null)
                foreach (var report in reports)
                    if (report.imports?.Count > 0)
                        foreach (var type in report.types) imports[type.name] = report.imports;
            if (edges == null)
                foreach (var key in types.Keys)
                {
                    var simple = key.Substring(key.LastIndexOf('.') + 1);
                    unique[simple] = unique.ContainsKey(simple) ? null : key;
                }
            // 名前での照合に使う表なので、呼び出し先が分かっているDLLには要らない
            if (edges == null)
            {
                byName = Index(members, m => m.name);
                byType = Index(members, m => (m.type, m.name));
            }
            try { Trace(members, edges); }
            catch (InspectionLimitException e) { Stopped = e.Message; }
        }

        void Trace(List<CodeMember> members, Func<CodeMember, IEnumerable<CodeMember>> edges)
        {
            // DLLはILで解決済みなので、名前から派生型を逆引きする表は不要。
            if (edges == null)
            {
                foreach (var type in types.Keys)
                foreach (var b in Chain(type))
                {
                    if (!derived.TryGetValue(b, out var set)) derived[b] = set = new HashSet<string>();
                    set.Add(type);
                }
            }
            // 行き先は型と名前だけで決まる。同じ型から同じ名前を一度たどれば、行き先はすべて届いている
            Func<CodeMember, IEnumerable<CodeMember>> Follow()
            {
                var followed = new Dictionary<string, HashSet<string>>();
                IEnumerable<CodeMember> Next(CodeMember from)
                {
                    if (!followed.TryGetValue(from.type, out var done)) followed[from.type] = done = new HashSet<string>();
                    foreach (var reference in from.refs)
                    {
                        if (!done.Add(reference)) continue;
                        foreach (var to in Resolve(from, reference)) yield return to;
                    }
                }
                return Next;
            }
            edges ??= Follow();
            var queue = new Queue<CodeMember>();
            // 早く動くきっかけから順に広げるので、最初に届いたきっかけがいちばん早い
            foreach (var group in members.Select(m => (Member: m, Trigger: EntryTrigger(m))).Where(e => e.Trigger != CodeTrigger.Unknown).GroupBy(e => e.Trigger).OrderBy(g => g.Key))
            {
                tracingOnAdd = group.Key == CodeTrigger.OnAdd;
                foreach (var (member, trigger) in group)
                    if (!reached.ContainsKey(member)) { reached[member] = (trigger, null); queue.Enqueue(member); }
                while (queue.Count > 0)
                {
                    var from = queue.Dequeue();
                    foreach (var to in edges(from))
                    {
                        Visit();
                        if (!reached.ContainsKey(to)) { reached[to] = (group.Key, from); queue.Enqueue(to); }
                    }
                }
            }
            if (crowded.Count == 0) return;

            // つなぐのを諦めた名前から先は、すぐ動くとは決められないが、そうでないとも言えない
            tracingOnAdd = false;
            edges = Follow();
            void Doubt(CodeMember m)
            {
                Visit();
                if (!(reached.TryGetValue(m, out var r) && r.Trigger == CodeTrigger.OnAdd) && Ambiguous.Add(m)) queue.Enqueue(m);
            }
            foreach (var name in crowded) foreach (var m in byName[name]) Doubt(m);
            while (queue.Count > 0) foreach (var to in edges(queue.Dequeue())) Doubt(to);
        }

        public IEnumerable<(CodeMember Member, CodeTrigger Trigger)> Reached => reached.Select(r => (r.Key, r.Value.Trigger));
        public IEnumerable<string> Ancestors(string type) => Chain(type);
        public readonly HashSet<CodeMember> Ambiguous = new HashSet<CodeMember>();
        readonly HashSet<string> crowded = new HashSet<string>();
        bool tracingOnAdd;

        public (CodeTrigger, string) Find(CodeMember member)
        {
            if (!reached.TryGetValue(member, out var r)) return (CodeTrigger.Unknown, null);
            if (r.From == null && member.type != null && member.name != null) return (r.Trigger, null);
            if (r.From != null && reached[r.From].From == null)
            {
                var end = Visible(member) ? Display(member) : null;
                var caller = Visible(r.From) ? Display(r.From) : null;
                return (r.Trigger, end == null || caller == null || end == caller ? null : caller + " → " + end);
            }
            // 末端の2件と根元の3件を残す。元の深さと表示上の重複は省略前に判定する。
            var steps = new CodeMember[6];
            int count = 0, depth = 0;
            for (var m = member; m != null; m = reached[m].From)
            {
                if (++depth > 256)
                {
                    Add(null);
                    break;
                }
                if (!Visible(m)) continue;
                if (count == 0 || !SameLabel(steps[count - 1], m)) Add(m);
            }
            void Add(CodeMember step)
            {
                if (count < steps.Length) steps[count++] = step;
                else
                {
                    steps[2] = null;
                    steps[3] = steps[4];
                    steps[4] = steps[5];
                    steps[5] = step;
                }
            }
            if (count == 0) return (r.Trigger, null);
            var text = new string[count];
            for (var i = 0; i < count; i++) text[count - i - 1] = steps[i] == null ? "…" : Display(steps[i]);
            return (r.Trigger, count > 1 ? string.Join(" → ", text) : null);
        }

        // コンパイラが作った型では、作った側のメソッドが経路に出る。
        static bool Visible(CodeMember m) => !m.type.StartsWith("<", StringComparison.Ordinal) || m.type == "<Module>";

        // 表示する型は最後のドットより後だけ。名前が異なってもラムダの表示は元のメソッドと重なる。
        static bool SameLabel(CodeMember a, CodeMember b)
        {
            if (a.name != b.name)
                return (a.name.StartsWith("<", StringComparison.Ordinal) || b.name.StartsWith("<", StringComparison.Ordinal)) &&
                    Display(a) == Display(b);
            return a.type == b.type || a.type.AsSpan(a.type.LastIndexOf('.') + 1).SequenceEqual(b.type.AsSpan(b.type.LastIndexOf('.') + 1));
        }

        public static string Display(CodeMember m)
        {
            var type = m.type.Substring(m.type.LastIndexOf('.') + 1);
            if (m.name == ".cctor") return type + "（型の初期化）";
            if (m.name == ".ctor") return type + "（生成時）";
            // ラムダ式は「<元のメソッド>b__番号」になる
            var end = m.name.IndexOf('>');
            return type + "." + (end > 1 && m.name[0] == '<' ? m.name.Substring(1, end - 1) : m.name);
        }

        readonly Dictionary<string, HashSet<string>> chains = new Dictionary<string, HashSet<string>>();
        int cachedAncestors;
        HashSet<string> Chain(string type)
        {
            if (chains.TryGetValue(type, out var cached))
            {
                Visit(cached.Count);
                return cached;
            }
            var seen = new HashSet<string>();
            var queue = new Queue<string>();
            queue.Enqueue(type);
            while (queue.Count > 0)
            {
                var t = queue.Dequeue();
                Visit();
                if (!seen.Add(t)) continue;
                if (!types.TryGetValue(t, out var parts)) continue;
                Visit(parts.Count);
                foreach (var part in parts)
                {
                    Visit(part.bases.Count);
                    foreach (var b in part.bases) queue.Enqueue(TypeKey(t, b));
                }
            }
            if (cachedAncestors + seen.Count <= 100000)
            {
                chains.Add(type, seen);
                cachedAncestors += seen.Count;
            }
            return seen;
        }

        static readonly List<CodeMember> None = new List<CodeMember>();

        // 継承先で置き換えられたメソッドやインターフェースの実装も、どれが呼ばれるか分からないので含める
        IEnumerable<CodeMember> Own(string type, string name)
        {
            var chain = Chain(type);
            HashSet<string> children = null;
            if (name[0] != '.' && derived.TryGetValue(type, out children)) Visit(children.Count);
            // 型が分かっても宣言のない名前は呼び出せない。直前の探索量の計上は省かない。
            return byName.ContainsKey(name) ? Matching(chain, children, name) : None;
        }

        IEnumerable<CodeMember> Matching(HashSet<string> chain, HashSet<string> children, string name)
        {
            foreach (var type in chain)
                if (byType.TryGetValue((type, name), out var list))
                    foreach (var m in list) yield return m;
            if (children == null) yield break;
            foreach (var type in children)
                if (byType.TryGetValue((type, name), out var list))
                    foreach (var m in list) yield return m;
        }

        // 左側の型が分からない呼び出しは、同じ名前のメソッドすべてに届くとみなす。
        // ただしStartやAddのように多くの型にある名前までつなぐと、ありえない経路だらけになるので諦める
        IEnumerable<CodeMember> Any(string name)
        {
            var list = byName[name];
            Visit(list.Count);
            if (list.Select(m => m.type).Distinct().Take(6).Count() <= 5) return list;
            if (tracingOnAdd) crowded.Add(name);
            return None;
        }

        IEnumerable<CodeMember> Creation(string type) =>
            types.ContainsKey(type) ? new[] { ".cctor", ".ctor", "~" + type, Operator }.Concat(Implicit).SelectMany(n => Own(type, n)) : None;

        /// <summary>アセットの読み込みや値の生成で、Unityがその場で呼ぶメソッド（2022.3で確認）</summary>
        public static readonly HashSet<string> LoadedCalls = new HashSet<string> { ".ctor", ".cctor", "Awake", "OnEnable", "OnValidate", "OnAfterDeserialize", "OnBeforeSerialize", "CreateGUI", "OnGUI" };
        /// <summary>どんなアセットでも読み込めるメソッド。型を絞らなければ、保留したどの型が読み込まれるか分からない</summary>
        public static readonly HashSet<string> Loaders = new HashSet<string>
        {
            "LoadAssetAtPath", "LoadMainAssetAtPath", "LoadAllAssetsAtPath", "LoadAllAssetRepresentationsAtPath", "LoadPrefabContents", "OpenScene", "InstantiatePrefab", "LoadSerializedFileAndForget",
        };
        public static bool IsLoader(string type, string method) => Loaders.Contains(method) || IsResourceLoad(type, method);

        public static bool IsResourceLoad(string type, string method) =>
            (type == "Resources" || type == "EditorGUIUtility") && method.StartsWith("Load", StringComparison.Ordinal);

        // 自作のスクリプトを含まないアセット。画像やUIの読み込みは起動時にもよく行われる
        static readonly HashSet<string> PlainAssets = new HashSet<string>((
            "Texture Texture2D Texture3D Cubemap RenderTexture CustomRenderTexture Sprite Material Shader ComputeShader Mesh AnimationClip AnimatorController RuntimeAnimatorController AvatarMask Avatar " +
            "AudioClip AudioMixer AudioMixerGroup TextAsset MonoScript SceneAsset DefaultAsset VisualTreeAsset StyleSheet ThemeStyleSheet Font GUISkin").Split(' '));
        public static bool AnyAsset(string type) => !PlainAssets.Contains(type.Substring(type.LastIndexOf('.') + 1));

        List<CodeMember> loadable;
        IEnumerable<CodeMember> Loaded(CodeMember from, string type)
        {
            if (type.Length > 0)
            {
                var key = TypeKey(from.type, type);
                // 型を指定した読み込みや生成。再生中だけ動くものは除く
                if (types.ContainsKey(key)) return LoadedCalls.SelectMany(n => Own(key, n)).Where(m => EntryTrigger(m) != CodeTrigger.OnPlay);
                if (!AnyAsset(type)) return None;
            }
            loadable ??= LoadedCalls.Where(byName.ContainsKey).SelectMany(n => byName[n]).Where(m => EntryTrigger(m) == CodeTrigger.OnEdit).ToList();
            Visit(loadable.Count);
            return loadable;
        }

        /// <summary>DLLから、名前の分かっているスクリプトへの呼び出し</summary>
        public IEnumerable<CodeMember> FromDll(string reference)
        {
            var colon = reference.IndexOf(':');
            return reference[0] == '"' || reference[0] == '@' || LocalType("", reference.Substring(0, colon)) ? Resolve(Outside, reference) : None;
        }
        static readonly CodeMember Outside = new CodeMember { type = "", name = "" };

        /// <summary>より早いきっかけで届いたなら記録する</summary>
        public bool Reach(CodeMember member, CodeTrigger trigger, CodeMember from)
        {
            if (reached.TryGetValue(member, out var r) && r.Trigger <= trigger) return false;
            reached[member] = (trigger, from);
            return true;
        }

        public IEnumerable<CodeMember> Resolve(CodeMember from, string reference)
        {
            Visit();
            if (reference[0] == '"')
            {
                // 文字列で渡された名前。型の名前なら値を作るとみなす
                var text = reference.Substring(1);
                var named = TypeKey(from.type, text);
                if (types.ContainsKey(named)) return Creation(named);
                return byName.ContainsKey(text) ? Any(text) : None;
            }
            if (reference[0] == '@') return Loaded(from, reference.Substring(1));
            var dot = reference.IndexOf(':');
            if (dot < 0) dot = reference.LastIndexOf('.');
            if (dot > 0)
            {
                var receiverName = reference.Substring(0, dot);
                var key = TypeKey(from.type, receiverName);
                if (receiverName.Contains(".") && reference[dot] == '.')
                {
                    if (types.ContainsKey(key)) return Own(key, ".cctor").Concat(Own(key, reference.Substring(dot + 1)));
                    key = TypeKey(from.type, receiverName.Substring(receiverName.LastIndexOf('.') + 1));
                }
                if (key != receiverName) { reference = key + reference.Substring(dot); dot = key.Length; }
            }
            // 静的参照のように見えても、型でなければ元のプロパティなどをたどる。
            if (dot > 0 && reference.EndsWith(":.cctor", StringComparison.Ordinal) && !types.ContainsKey(reference.Substring(0, dot)))
                return Resolve(from, reference.Substring(0, dot));
            if (dot > 0 && reference.EndsWith(":.ctor", StringComparison.Ordinal)) return Creation(reference.Substring(0, dot));
            if (dot > 0 && reference[dot] == ':' && reference[dot + 1] == '<')
            {
                // List<B>と書いてもBの値は作られないが、このパッケージの型やメソッドに渡した型引数は、その中でnew T()されうる
                var generic = TypeKey(from.type, reference.Substring(dot + 2));
                return types.ContainsKey(generic) || byName.ContainsKey(generic) || Makers.Contains(generic) ? Creation(reference.Substring(0, dot)) : None;
            }
            if (dot < 0)
            {
                // 型の名前を書くだけでは値は作られないが、「B b = 1;」のような代入で型変換が動くことはある
                if (byName.ContainsKey(Operator))
                {
                    var typeKey = TypeKey(from.type, reference);
                    if (types.ContainsKey(typeKey)) return Own(typeKey, Operator);
                }
                if (!byName.ContainsKey(reference)) return None;
                // 別の名前空間の同名型が混ざると外側の型が循環することがある。
                var remaining = types.Count + 1;
                for (var type = from.type; !string.IsNullOrEmpty(type) && remaining-- > 0; type = types.TryGetValue(type, out var parts) ? parts[0].outer : null)
                {
                    var own = Own(type, reference).ToList();
                    if (own.Count > 0) return own;
                }
                return None;
            }
            var name = reference.Substring(dot + 1);
            if (!byName.ContainsKey(name)) return None;
            var receiver = reference.Substring(0, dot);
            if (receiver == "this" || receiver == "base") return Own(from.type, name);
            if (types.ContainsKey(receiver)) return Own(receiver, name);
            if (reference[dot] == ':')
            {
                Visit(byName[name].Count);
                return byName[name].Where(m => m.extension);
            }
            // 大文字で始まり、このパッケージの型でもメンバーでもない名前は外部の型（File.Deleteなど）
            return receiver.Length > 0 && char.IsUpper(receiver[0]) && !byName.ContainsKey(receiver) ? None : Any(name);
        }

        /// <summary>usingやforeach、文字列の結合などから、名前を書かずに呼ばれるメンバー。値を作った時点で動きうるとみなす</summary>
        public static readonly string[] Implicit = { "Dispose", "DisposeAsync", "Finalize", "GetEnumerator", "GetAsyncEnumerator", "ToString", "this[]" };

        /// <summary>型引数や型情報で受け取った型の値を作る、標準のメソッド</summary>
        public static readonly HashSet<string> Makers = new HashSet<string> { "CreateInstance", "AddComponent", "GetWindow", "GetWindowWithRect", "CreateWindow" };
        public const string Operator = "operator";

        static readonly HashSet<string> Messages = new HashSet<string> { "Awake", "Start", "Update", "LateUpdate", "FixedUpdate", "CreateGUI" };
        static readonly string[] EditorUi = { "Editor", "EditorWindow", "PropertyDrawer", "DecoratorDrawer", "MaterialEditor", "ShaderGUI", "ScriptableWizard", "EditorTool", "PopupWindowContent", "SettingsProvider" };
        static readonly string[] CompilerTypes = { "DiagnosticAnalyzer", "DiagnosticSuppressor", "ISourceGenerator", "IIncrementalGenerator" };

        /// <summary>きっかけの判定に使う、継承先と属性の特徴。メンバーごとに調べ直さないよう、型ごとに覚える</summary>
        sealed class Traits
        {
            public bool Plain, Load, Always, Compiler, Importer, Modification, Build, Ui, Behaviour, Scriptable, Udon, Singleton;
        }
        readonly Dictionary<string, Traits> traits = new Dictionary<string, Traits>();

        Traits Describe(string type, List<CodeType> parts)
        {
            if (traits.TryGetValue(type, out var known)) return known;
            Visit(parts.Count);
            var result = new Traits { Plain = true };
            foreach (var part in parts)
            {
                if (part.bases.Count != 0) result.Plain = false;
                if (part.attributes.Contains("InitializeOnLoad")) result.Load = true;
                if (part.attributes.Contains("ExecuteInEditMode") || part.attributes.Contains("ExecuteAlways")) result.Always = true;
            }
            if (!result.Plain)
            {
                var chain = Chain(type);
                result.Compiler = chain.Overlaps(CompilerTypes);
                result.Importer = chain.Contains("AssetPostprocessor") || chain.Contains("ScriptedImporter");
                result.Modification = chain.Contains("AssetModificationProcessor");
                result.Build = chain.Any(b => b.StartsWith("IPreprocess", StringComparison.Ordinal) || b.StartsWith("IPostprocess", StringComparison.Ordinal) || b.StartsWith("IVRCSDK", StringComparison.Ordinal) || b == "IProcessScene" || b == "IProcessSceneWithReport");
                result.Ui = chain.Overlaps(EditorUi);
                result.Behaviour = chain.Contains("MonoBehaviour");
                result.Udon = chain.Contains("UdonSharpBehaviour");
                result.Scriptable = chain.Contains("ScriptableObject");
                result.Singleton = chain.Contains("ScriptableSingleton");
            }
            return traits[type] = result;
        }

        CodeTrigger EntryTrigger(CodeMember m)
        {
            if (m.attributes.Count > 0)
            {
                var attributes = m.attributes;
                if (attributes.Contains("InitializeOnLoadMethod") || attributes.Contains("DidReloadScripts") || attributes.Contains("ModuleInitializer")) return CodeTrigger.OnAdd;
                if (attributes.Contains("InitializeOnEnterPlayMode") || attributes.Contains("RuntimeInitializeOnLoadMethod")) return CodeTrigger.OnPlay;
                if (attributes.Contains("PostProcessBuild") || attributes.Contains("PostProcessScene")) return CodeTrigger.OnBuild;
                if (attributes.Contains("MenuItem") || attributes.Contains("ContextMenu") || attributes.Contains("OnOpenAsset") ||
                    attributes.Contains("SettingsProvider") || attributes.Contains("Shortcut")) return CodeTrigger.OnOperation;
            }
            if (m.type == "<Module>" && m.name == ".cctor") return CodeTrigger.OnAdd;
            if (!types.TryGetValue(m.type, out var parts)) return CodeTrigger.Unknown;
            Visit();
            var type = Describe(m.type, parts);
            if (m.name == ".cctor" && type.Load) return CodeTrigger.OnAdd;
            if (type.Plain) return CodeTrigger.Unknown;
            if (type.Compiler) return CodeTrigger.OnAdd;
            var callback = m.name.StartsWith("On", StringComparison.Ordinal);
            // Unityは、素材の読み込みやシーンの復元のために自分で値を作る
            var created = m.name == ".ctor" || m.name == ".cctor";
            if ((created || m.name == "GetVersion" || m.name == "GetPostprocessOrder") && type.Importer) return CodeTrigger.OnAdd;
            if (created && !type.Ui && (type.Behaviour || type.Scriptable)) return CodeTrigger.OnEdit;
            if (callback && type.Importer) return CodeTrigger.OnAdd;
            if (callback && type.Modification) return CodeTrigger.OnEdit;
            if (callback && type.Build) return CodeTrigger.OnBuild;
            callback |= Messages.Contains(m.name);
            if (type.Ui) return callback ? CodeTrigger.OnOperation : CodeTrigger.Unknown;
            if (m.name == "OnValidate" || m.name == "Reset" || m.name == "OnAfterDeserialize" || m.name == "OnBeforeSerialize" || m.name.StartsWith("OnDrawGizmos", StringComparison.Ordinal)) return CodeTrigger.OnEdit;
            if (!callback) return CodeTrigger.Unknown;
            if (type.Always || type.Scriptable || type.Singleton) return CodeTrigger.OnEdit;
            return type.Behaviour || type.Udon ? CodeTrigger.OnPlay : CodeTrigger.Unknown;
        }
    }

    /// <summary>スクリプトとDLLで共通の規則</summary>
    static class CodeRules
    {
        public enum TypeUse { Initialize, Construct, Load }

        // 型引数を参照するだけのAPIと区別するため、メソッド名と宣言元を組にして照合する。
        public static readonly Dictionary<string, (string Owner, TypeUse Use)> TypedCalls = new Dictionary<string, (string, TypeUse)>
        {
            ["FromJson"] = ("UnityEngine.JsonUtility", TypeUse.Initialize),
            ["RunClassConstructor"] = ("System.Runtime.CompilerServices.RuntimeHelpers", TypeUse.Initialize),
            ["DeserializeObject"] = ("Newtonsoft.Json.JsonConvert", TypeUse.Construct),
            ["Deserialize"] = ("System.Text.Json.JsonSerializer", TypeUse.Construct),
            ["LoadAssetAsync"] = ("UnityEngine.AddressableAssets.Addressables", TypeUse.Load),
        };

        public const string XmlSerializer = "System.Xml.Serialization.XmlSerializer";

        public static bool MatchesOwner(string name, string owner) => name == owner ||
            owner == "UnityEngine.AddressableAssets.Addressables" && name == "UnityEngine.Addressables.Addressables";

        public sealed class Api
        {
            public string Namespace;
            public CodeKind Kind;
            /// <summary>nullならどのメンバーでも当てはまる</summary>
            public HashSet<string> Members;
            public HashSet<string> Except;
            public bool Matches(string member) => (Members == null || Members.Contains(member)) && (Except == null || !Except.Contains(member));
            public bool AlwaysReview(string member) => Kind is CodeKind.Credentials or CodeKind.Startup
                || Kind == CodeKind.NativeCode && member == "GetDelegateForFunctionPointer";
        }

        public static readonly Dictionary<string, List<Api>> ApiByType = new Dictionary<string, List<Api>>();

        static void Add(CodeKind kind, string ns, string typeNames, string members, string except = null)
        {
            foreach (var type in typeNames.Split(' '))
            {
                if (!ApiByType.TryGetValue(type, out var list)) ApiByType[type] = list = new List<Api>();
                list.Add(new Api
                {
                    Namespace = ns, Kind = kind,
                    Members = members == null ? null : new HashSet<string>(members.Split(' ')),
                    Except = except == null ? null : new HashSet<string>(except.Split(' ')),
                });
            }
        }

        static CodeRules()
        {
            Add(CodeKind.Process, "System.Diagnostics", "Process", "Start .ctor");
            Add(CodeKind.Process, "System.Diagnostics", "ProcessStartInfo", ".ctor FileName Arguments");
            Add(CodeKind.Process, "UnityEditor", "EditorUtility", "OpenWithDefaultApp");
            Add(CodeKind.Process, "System.Management", "ManagementClass ManagementObject", ".ctor InvokeMethod");
            Add(CodeKind.Network, "UnityEngine.Networking", "UnityWebRequest UnityWebRequestTexture UnityWebRequestAssetBundle UnityWebRequestMultimedia", ".ctor Get Post Put Delete Head GetTexture GetAssetBundle GetAudioClip SendWebRequest");
            Add(CodeKind.Network, "UnityEngine", "WWW", ".ctor LoadFromCacheOrDownload");
            Add(CodeKind.Network, "System.Net", "WebClient", ".ctor DownloadData DownloadDataAsync DownloadDataTaskAsync DownloadFile DownloadFileAsync DownloadFileTaskAsync DownloadString DownloadStringAsync DownloadStringTaskAsync " +
                "UploadData UploadDataAsync UploadDataTaskAsync UploadFile UploadFileAsync UploadFileTaskAsync UploadString UploadStringAsync UploadStringTaskAsync UploadValues UploadValuesAsync UploadValuesTaskAsync OpenRead OpenReadAsync OpenReadTaskAsync OpenWrite OpenWriteAsync OpenWriteTaskAsync");
            Add(CodeKind.Network, "System.Net", "HttpListener", ".ctor Start GetContext GetContextAsync BeginGetContext");
            Add(CodeKind.Network, "System.Net", "WebRequest HttpWebRequest FtpWebRequest", "Create CreateHttp CreateDefault GetResponse GetResponseAsync BeginGetResponse GetRequestStream GetRequestStreamAsync BeginGetRequestStream");
            Add(CodeKind.Network, "System.Net", "Dns", "GetHostEntry GetHostEntryAsync GetHostAddresses GetHostAddressesAsync GetHostByName Resolve");
            Add(CodeKind.Network, "System.Net.Http", "HttpClient", ".ctor GetAsync GetByteArrayAsync GetStreamAsync GetStringAsync PostAsync PutAsync PatchAsync DeleteAsync Send SendAsync");
            Add(CodeKind.Network, "System.Net.Http", "HttpMessageInvoker", "Send SendAsync");
            Add(CodeKind.Network, "System.Net.Sockets", "TcpClient", ".ctor Connect ConnectAsync BeginConnect");
            Add(CodeKind.Network, "System.Net.Sockets", "TcpListener", ".ctor Start AcceptSocket AcceptSocketAsync BeginAcceptSocket AcceptTcpClient AcceptTcpClientAsync BeginAcceptTcpClient");
            Add(CodeKind.Network, "System.Net.Sockets", "UdpClient", ".ctor Connect Send SendAsync BeginSend Receive ReceiveAsync BeginReceive");
            Add(CodeKind.Network, "System.Net.Sockets", "Socket", ".ctor Connect ConnectAsync BeginConnect Listen Accept AcceptAsync BeginAccept Send SendAsync BeginSend SendTo SendToAsync BeginSendTo SendFile SendFileAsync BeginSendFile SendPacketsAsync " +
                "Receive ReceiveAsync BeginReceive ReceiveFrom ReceiveFromAsync BeginReceiveFrom ReceiveMessageFrom ReceiveMessageFromAsync BeginReceiveMessageFrom");
            Add(CodeKind.Network, "System.Net.WebSockets", "ClientWebSocket", ".ctor ConnectAsync SendAsync ReceiveAsync");
            Add(CodeKind.Network, "System.Net.WebSockets", "WebSocket", "SendAsync ReceiveAsync");
            Add(CodeKind.Network, "System.Net.Mail", "SmtpClient", ".ctor Send SendAsync SendMailAsync");
            Add(CodeKind.Network, "BestHTTP", "HTTPRequest", ".ctor Send");
            Add(CodeKind.Reflection, "System.Reflection", "MethodInfo MethodBase ConstructorInfo", "Invoke");
            Add(CodeKind.Reflection, "Microsoft.CSharp.RuntimeBinder", "Binder", "Invoke InvokeMember InvokeConstructor");
            Add(CodeKind.Reflection, "System", "Activator", "CreateInstance");
            Add(CodeKind.Install, "UnityEditor.PackageManager", "Client", "Add AddAndRemove Embed");
            Add(CodeKind.Install, "UnityEditor", "AssetDatabase", "ImportPackage");
            Add(CodeKind.DynamicCode, "System.Reflection", "Assembly", "Load LoadFrom LoadFile UnsafeLoadFrom LoadWithPartialName");
            Add(CodeKind.DynamicCode, "System", "AppDomain", "Load ExecuteAssembly DefineDynamicAssembly");
            Add(CodeKind.DynamicCode, "System", "Type", "GetTypeFromProgID GetTypeFromCLSID");
            Add(CodeKind.DynamicCode, "System", "Activator", "CreateInstanceFrom CreateComInstanceFrom");
            Add(CodeKind.DynamicCode, "System.Reflection.Emit", "AssemblyBuilder", "DefineDynamicAssembly");
            Add(CodeKind.DynamicCode, "System.Reflection.Emit", "DynamicMethod", ".ctor");
            Add(CodeKind.DynamicCode, "Microsoft.CSharp", "CSharpCodeProvider", ".ctor");
            Add(CodeKind.DynamicCode, "Microsoft.CodeAnalysis.CSharp.Scripting", "CSharpScript", "EvaluateAsync RunAsync Create");
            Add(CodeKind.DynamicCode, "Microsoft.CodeAnalysis.CSharp", "CSharpCompilation", "Create");
            Add(CodeKind.NativeCode, "System.Runtime.InteropServices", "Marshal", "GetDelegateForFunctionPointer");
            Add(CodeKind.NativeCode, "System.Runtime.InteropServices", "NativeLibrary", "Load TryLoad");
            Add(CodeKind.Registry, "Microsoft.Win32", "Registry", null);
            Add(CodeKind.Registry, "Microsoft.Win32", "RegistryKey", "OpenBaseKey OpenRemoteBaseKey OpenSubKey SetValue CreateSubKey DeleteSubKey DeleteSubKeyTree DeleteValue");
            Add(CodeKind.Credentials, "System.Security.Cryptography", "ProtectedData", "Unprotect");
            Add(CodeKind.Credentials, "VRC.Core", "ApiCredentials", null);
            Add(CodeKind.Startup, "System.Environment", "SpecialFolder", "Startup CommonStartup");
            Add(CodeKind.Identity, "System", "Environment", "UserName MachineName UserDomainName");
            Add(CodeKind.Identity, "UnityEngine", "SystemInfo", "deviceUniqueIdentifier deviceName");
            Add(CodeKind.Identity, "System.Management", "ManagementObjectSearcher", ".ctor");
            Add(CodeKind.Patch, "HarmonyLib", "Harmony", ".ctor Patch PatchAll CreateAndPatchAll");
            Add(CodeKind.Patch, "MonoMod.RuntimeDetour", "Hook ILHook Detour NativeDetour", ".ctor");
            Add(CodeKind.Delete, "System.IO", "File Directory FileInfo DirectoryInfo FileSystemInfo", "Delete");
            Add(CodeKind.FileWrite, "System.IO", "Directory", "Move");
            Add(CodeKind.FileWrite, "UnityEditor", "AssetDatabase", "MoveAsset CopyAsset RenameAsset");
            Add(CodeKind.Delete, "UnityEditor", "FileUtil", "DeleteFileOrDirectory");
            Add(CodeKind.PersonalFolder, "System", "Environment", "GetFolderPath GetEnvironmentVariable ExpandEnvironmentVariables");
            Add(CodeKind.FileWrite, "System.IO", "File", "WriteAllText WriteAllBytes WriteAllLines AppendAllText AppendAllLines WriteAllTextAsync WriteAllBytesAsync WriteAllLinesAsync Create CreateText Open OpenWrite AppendText Copy Move Replace");
            Add(CodeKind.FileWrite, "System.IO", "FileInfo", "Create CreateText OpenWrite AppendText CopyTo MoveTo Replace");
            Add(CodeKind.FileWrite, "System.IO", "StreamWriter BinaryWriter FileStream", ".ctor");
            Add(CodeKind.FileWrite, "UnityEditor", "FileUtil", "CopyFileOrDirectory MoveFileOrDirectory ReplaceFile ReplaceDirectory");
            Add(CodeKind.FileWrite, "System.IO.Compression", "ZipFile ZipFileExtensions", "ExtractToDirectory ExtractToFile");
            Add(CodeKind.OpenUrl, "UnityEngine", "Application", "OpenURL");
        }

        public static Api Find(string ns, string type, string member)
        {
            if (ApiByType.TryGetValue(type, out var list))
                foreach (var api in list)
                    if (api.Namespace == ns && api.Matches(member)) return api;
            return null;
        }

        // 時間切れは「途中までしか読めませんでした」になる。照合に時間のかかる細工で解析を止められないようにするため
        static Regex Pattern(string pattern) => new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(0.5));

        // 行頭の空白に改行を含めると、改行を並べただけの.metaで照合が時間切れになる
        public static readonly Regex AnalyzerLabel = Pattern(@"(?:^|\n)[ \t]*-\s*[""']?RoslynAnalyzer\b");
        // コメントや他の引数の引用符内にあるオプションらしい文字列は読み飛ばす。
        public static readonly Regex CompilerOption = Pattern(
            @"(?<!\S)(?:#[^\r\n]*|""(?<option>@)(?<value>[^""\r\n]+)""|[-/](?<option>unsafe[+-]?)(?=\s|$)|" +
            @"(?:(?<option>@)|[-/](?<option>a|analyzer|r|reference|d|define)[ \t]*:)[ \t]*(?:""(?<value>[^""\r\n]+)""|(?<value>[^\s""]+))|[^\s""]*""[^""\r\n]*"")");
        public static readonly Regex ScopedRegistries = Pattern(@"""scopedRegistries""\s*:\s*\[\s*\{");
        public static readonly Regex Dependencies = Pattern(@"""(?:dependencies|vpmDependencies)""\s*:\s*\{([^{}]*)\}");
        public static readonly Regex DependencyUrl = Pattern(@":\s*""((?:git|ssh|https?|file)[:+@][^""]*)""");

        static readonly Regex Credentials = Pattern(@"[\\/]User Data\b|^Login Data$|logins\.json|key4\.db|cookies\.sqlite|Local Storage[\\/]+leveldb|discord(canary|ptb)?[\\/]+Local|wallet\.dat|nkbihfbeogaeaoehlefnkodbefgpgknn|[\\/]\.ssh\b|\bid_(rsa|ed25519)\b|loginusers\.vdf|authcookie_|api/1/auth/user|Telegram Desktop[\\/]+tdata|[\\/]Exodus[\\/]");
        static readonly Regex SuspiciousHost = Pattern(@"discord(app)?\.com/api/(v\d+/)?webhooks|api\.telegram\.org|pastebin\.com/raw|transfer\.sh|gofile\.io|webhook\.site|ngrok(-free)?\.(io|app)|trycloudflare\.com|cdn\.discordapp\.com/attachments|//(file\.io|bit\.ly|tinyurl\.com)/|https?://(?!127\.|0\.0\.0\.0|10\.|192\.168\.|172\.(?:1[6-9]|2\d|3[01])\.|169\.254\.)\d{1,3}(\.\d{1,3}){3}");
        static readonly Regex Startup = Pattern(@"CurrentVersion[\\/]+(Run|Winlogon)|Image File Execution Options|Windows Defender[\\/]+Exclusions|Add-MpPreference|Start Menu[\\/]+Programs[\\/]+Startup|schtasks[^\r\n]{0,200}/create|LaunchAgents[\\/]");
        static readonly Regex Shell = Pattern(@"^([^\r\n ]{0,200}[\\/])?(cmd|powershell|pwsh|mshta|wscript|cscript|regsvr32|rundll32|certutil|bitsadmin)(\.exe\b|\s+[-/])|^/bin/(ba|z)?sh$");
        static readonly Regex HiddenShell = Pattern(@"-(e|en|enc|encodedcommand)\s+[A-Za-z0-9+/=]{16}|\.Download(String|File|Data)\(|Invoke-Expression|\bIEX\b *[(\$]|-w(indowstyle)?\s+hidden|certutil[^\r\n]{0,200}-(urlcache|decode)|mshta\s+http");
        static readonly Regex Guard = Pattern(@"ImportGuard[\\/]+approved\.json|PackageQuarantine\b");
        static readonly Regex Manifest = Pattern(@"Packages[\\/]+(vpm-)?manifest\.json$");
        static readonly Regex Url = Pattern(@"\b(?:https?|wss?|ftp)://([^/\s:?#""'<>\\{}]+)");
        static readonly Regex Base64 = Pattern(@"^(?:[A-Za-z0-9+/_-]{16,}\s+)*[A-Za-z0-9+/_-]+={0,2}\s*\z"); // 短い単語の並ぶ普通の文は含めない
        static readonly Regex CodeFile = Pattern(@"^[^<>|\r\n]{0,200}\.(cs|dll|winmd|dylib|so|asmdef|asmref|rsp|exe|bat|ps1|vbs)$");
        static readonly Regex DangerousNative = new Regex(
            @"^(VirtualAllocEx|VirtualProtectEx|WriteProcessMemory|ReadProcessMemory|CreateRemoteThread(Ex)?|NtCreateThreadEx|QueueUserAPC|SetWindowsHookEx|GetAsyncKeyState|GetKeyboardState|URLDownloadToFile|ShellExecute(Ex)?|WinExec|CreateProcess|CryptUnprotectData|MiniDumpWriteDump|VirtualAlloc|VirtualProtect)[AW]?$");

        /// <summary>名前を文字列で受け取って、メソッドを呼んだり値を作ったりする標準のメソッド</summary>
        public static readonly HashSet<string> Invokers = new HashSet<string>
        {
            "GetMethod", "InvokeMember", "CreateDelegate", "SendMessage", "SendMessageUpwards", "BroadcastMessage", "Invoke", "InvokeRepeating", "StartCoroutine", "GetType", "CreateInstance",
        };

        /// <summary>「Outer+Tool, Assembly」のような書き方から、型の名前だけを取り出す</summary>
        public static string NameIn(string text)
        {
            var comma = text.IndexOf(',');
            return (comma > 0 ? text.Substring(0, comma) : text).Trim().Replace('+', '.');
        }

        public static bool IsDangerousNative(string function) => DangerousNative.IsMatch(function);

        // ネイティブDLLのインポート表にも頻出するため、動的な関数の取得はマネージド側の宣言で強調する。
        static bool DynamicImport(string function) => function is "LoadLibrary" or "LoadLibraryA" or "LoadLibraryW"
            or "LoadLibraryEx" or "LoadLibraryExA" or "LoadLibraryExW" or "GetProcAddress";

        public static CodeHit NativeHit(string library, string function, int line) =>
            new CodeHit { kind = CodeKind.NativeCode, what = string.IsNullOrEmpty(function) ? library : $"{library}の{function}", line = line,
                strong = IsDangerousNative(function) || DynamicImport(function) };

        public static bool IsMessage(string name) => name is "SendMessage" or "SendMessageUpwards" or "BroadcastMessage";

        [Flags]
        enum Candidate : byte { Credential = 1, Start = 2, GuardFile = 4, Command = 8, Hidden = 16, Host = 32, All = 63 }

        // 各選択肢に必ず現れる3文字を索引にする。下位5ビットの衝突は照合候補が増えるだけ。
        // 規則を追加したら、対応する候補とテストも増やす。
        static readonly List<(string Key, Candidate Kind)>[] Candidates = BuildCandidates();
        static List<(string Key, Candidate Kind)>[] BuildCandidates()
        {
            var map = new List<(string, Candidate)>[32768];
            void Add(Candidate kind, string keys)
            {
                foreach (var key in keys.Split(' '))
                {
                    var index = ((key[0] & 31) << 10) | ((key[1] & 31) << 5) | (key[2] & 31);
                    (map[index] ??= new List<(string, Candidate)>()).Add((key, kind));
                }
            }
            Add(Candidate.Credential, "User Login logins.json key4.db cookies.sqlite leveldb discord wallet.dat nkb .ssh id_ loginusers.vdf authcookie /1/ tdata Exodus");
            Add(Candidate.Start, "CurrentVersion Options Defender MpPreference Menu schtasks LaunchAgents");
            Add(Candidate.GuardFile, "ImportGuard PackageQuarantine");
            Add(Candidate.Command, ".exe bin");
            Add(Candidate.Hidden, ".Download IEX mshta");
            Add(Candidate.Host, ".com .org .sh .io .site .app .ly ://");
            return map;
        }

        static Candidate SelectRules(string text)
        {
            var result = (Candidate)0;
            var key = 0;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                // 日本語の文字はASCIIの照合語に含まれない。英字に変換されうる文字は従来どおり全規則に渡す。
                if (c > 127)
                {
                    if (c < '\u3040' || c > '\u30ff' && (c < '\u3400' || c > '\u9fff')) return Candidate.All;
                    key = 0;
                    continue;
                }
                if (c == '-') result |= Candidate.Hidden | Candidate.Command;
                if (c == '/') result |= Candidate.Command;
                key = ((key & 1023) << 5) | (c & 31);
                if (result == Candidate.All) return result;
                var choices = Candidates[key];
                if (choices == null || i < 2) continue;
                foreach (var (word, kind) in choices)
                    if ((result & kind) == 0 && word.Length <= text.Length - i + 2 &&
                        string.Compare(text, i - 2, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) == 0)
                        result |= kind;
            }
            return result;
        }

        public static IEnumerable<CodeHit> TextHits(string text, int line, string prefix = "", int depth = 0)
        {
            if (text.Length < 3) yield break;
            // 見られたくない文字列をわざわざ隠していたら、それだけで確かめる理由になる
            var hidden = prefix.Length > 0;
            CodeHit Hit(CodeKind kind, string what, bool strong) => new CodeHit { kind = kind, what = prefix + Shorten(what), line = line, strong = strong || hidden };
            var rules = SelectRules(text);
            var period = text.IndexOf('.') >= 0;
            var slash = text.IndexOf('/') >= 0;
            if ((rules & Candidate.Credential) != 0 && Credentials.IsMatch(text)) yield return Hit(CodeKind.Credentials, text, true);
            if ((rules & Candidate.Start) != 0 && Startup.IsMatch(text)) yield return Hit(CodeKind.Startup, text, true);
            if ((rules & Candidate.GuardFile) != 0 && Guard.IsMatch(text)) yield return Hit(CodeKind.Guard, text, true);
            if (period && (slash || text.IndexOf('\\') >= 0) && Manifest.IsMatch(text)) yield return Hit(CodeKind.Install, text, false);
            if ((rules & Candidate.Hidden) != 0 && HiddenShell.IsMatch(text)) yield return Hit(CodeKind.Process, text, true);
            else if ((rules & Candidate.Command) != 0 && Shell.IsMatch(text)) yield return Hit(CodeKind.Process, text, false);
            if (period && (rules & Candidate.Host) != 0 && SuspiciousHost.IsMatch(text)) yield return Hit(CodeKind.SuspiciousHost, text, true);
            else if (slash && text.IndexOf(':') >= 0)
                foreach (Match m in Url.Matches(text)) yield return Hit(CodeKind.Host, m.Groups[1].Value, false);

            // Type.GetType("System.Diagnostics.Process")のような、文字列経由の呼び出し
            if (period)
            {
                var comma = text.IndexOf(',');
                var end = comma > 0 ? comma : text.Length;
                var dot = text.LastIndexOf('.', end - 1, end);
                // System.TypeやSystem.Activatorは、保存形式の型名として文字列によく出る
                if (dot > 0 && dot + 1 < end && char.IsUpper(text[dot + 1]))
                {
                    var fullName = end == text.Length ? text : text.Substring(0, end);
                    if (fullName != "System.Type" && fullName != "System.Activator" && ApiByType.TryGetValue(fullName.Substring(dot + 1), out var apis))
                        foreach (var api in apis)
                            if (api.Namespace?.Length == dot && string.CompareOrdinal(fullName, 0, api.Namespace, 0, dot) == 0 && api.Kind <= CodeKind.NativeCode)
                            {
                                yield return Hit(api.Kind, $"{fullName}（名前を文字列で指定）", false);
                                break;
                            }
                }
            }

            if (depth > 2 || text.Length < 16 || period || text.IndexOf(':') >= 0 || !MayBeBase64(text) || !Base64.IsMatch(text)) yield break;
            var space = 0;
            foreach (var c in text) if (char.IsWhiteSpace(c)) space++;
            if (space != 0)
                text = string.Create(text.Length - space, text, (dest, src) =>
                {
                    var i = 0;
                    foreach (var c in src) if (!char.IsWhiteSpace(c)) dest[i++] = c;
                });
            text = text.Replace('-', '+').Replace('_', '/');
            // いくつかに分けて書かれた片割れは長さが半端なので、読めるところまで戻す
            var trimmed = text.TrimEnd('=');
            if (trimmed.Length % 4 == 0) text = trimmed;
            else if (text.Length % 4 != 0) text = trimmed.Substring(0, trimmed.Length / 4 * 4);
            byte[] data;
            try { data = Convert.FromBase64String(text); }
            catch (FormatException) { yield break; }
            foreach (var h in DataHits(data, line, "Base64で隠した", depth + 1)) yield return h;
        }

        // ほとんどの文字列は1文字見れば外せるので、正規表現の前にふるう
        static bool MayBeBase64(string text)
        {
            foreach (var c in text)
                if (!(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c == '+' || c == '/' || c == '_' || c == '-' || c == '=' || char.IsWhiteSpace(c))) return false;
            return true;
        }

        public static IEnumerable<CodeHit> DataHits(byte[] data, int line, string how, int depth)
        {
            if (data.Length > 60 && data[0] == 'M' && data[1] == 'Z')
            {
                yield return new CodeHit { kind = CodeKind.Hidden, what = how + "実行ファイル", line = line, strong = true };
                yield break;
            }
            if (data.Length > 60 && data[0] == 0x1F && data[1] == 0x8B)
            {
                yield return new CodeHit { kind = CodeKind.Hidden, what = how + "圧縮データ", line = line };
                yield break;
            }
            // PowerShellの-EncodedCommandはUTF-16
            var wide = data.Length >= 8 && data.Length % 2 == 0;
            for (var i = 1; wide && i < data.Length; i += 2) wide = data[i] == 0;
            var text = (wide ? Encoding.Unicode : Encoding.UTF8).GetString(data);
            foreach (var c in text)
                if (c == '\uFFFD' || c == 127 || c < 32 && c != 9 && c != 10 && c != 13) yield break;
            foreach (var h in TextHits(text, line, how + "文字: ", depth)) yield return h;
        }

        static string Shorten(string s)
        {
            s = Regex.Replace(s.Length > 400 ? s.Substring(0, 400) : s, @"[\p{Cc}\p{Cf}\s]+", " ").Trim();
            return s.Length > 90 ? s.Substring(0, 90) + "…" : s;
        }

        // 文字列の多い普通のメソッドで照合が時間切れにならない長さまでにする
        static string Join(string separator, List<string> texts)
        {
            var count = 0;
            var length = 0;
            foreach (var text in texts)
            {
                if (length + text.Length > 1 << 16) break;
                length += text.Length + separator.Length;
                count++;
            }
            return string.Create(length, (texts, count, separator), (dest, state) =>
            {
                var at = 0;
                for (var i = 0; i < state.count; i++)
                {
                    var text = state.texts[i];
                    text.AsSpan().CopyTo(dest.Slice(at));
                    at += text.Length;
                    state.separator.AsSpan().CopyTo(dest.Slice(at));
                    at += state.separator.Length;
                }
            });
        }

        /// <summary>1つのメソッドの中の組み合わせで意味が決まるものを足し、同じものをまとめる</summary>
        public static List<CodeHit> Finish(List<CodeHit> hits, List<string> texts, FileReport report)
        {
            // 追加の候補がないメソッドでは、検出一覧の複製と列挙子を作らない。
            if (hits.Count == 0 && texts.Count < 2) return hits;
            var join = false;
            if (texts.Count > 1)
                foreach (var text in texts)
                    if (text.IndexOf('.') >= 0) { join = true; break; }
            var combine = join;
            if (!combine)
                foreach (var hit in hits)
                    if (hit.kind == CodeKind.FileWrite || hit.kind == CodeKind.OpenUrl) { combine = true; break; }
            // 複合判定が必要な場合だけ、追加前の検出一覧を渡す。
            if (combine) report.Collect(hits, Together(hits.ToList(), texts, join));
            return hits.Count < 2 ? hits : hits.GroupBy(h => (h.kind, h.what, h.unqualifiedType)).Select(g => g.FirstOrDefault(h => h.strong) ?? g.First()).ToList();
        }

        static IEnumerable<CodeHit> Together(List<CodeHit> hits, List<string> texts, bool join)
        {
            var write = hits.FirstOrDefault(h => h.kind == CodeKind.FileWrite && h.target != null && CodeFile.IsMatch(h.target)) ??
                hits.FirstOrDefault(h => h.kind == CodeKind.FileWrite && h.target == null);
            var target = write == null ? null : write.target ?? texts.FirstOrDefault(t => CodeFile.IsMatch(t));
            // ブラウザ用のAPIでも、file:で始まるアドレスならパソコンの中のファイルを開く
            var local = hits.FirstOrDefault(h => h.kind == CodeKind.OpenUrl);
            var file = local == null ? null : texts.FirstOrDefault(t => t.StartsWith("file:", StringComparison.OrdinalIgnoreCase));
            if (file != null) yield return new CodeHit { kind = CodeKind.Process, what = Shorten(file), line = local.line };
            if (target != null) yield return new CodeHit { kind = CodeKind.CodeWrite, what = Shorten(target), line = write.line };
            // Concat、Join、StringBuilderなどで分けて書かれた接続先は、書かれた順につないでから見る
            if (join && !hits.Any(h => h.kind == CodeKind.SuspiciousHost))
            {
                Match MatchHost(string text) => (SelectRules(text) & Candidate.Host) != 0 ? SuspiciousHost.Match(text) : Match.Empty;
                var joined = MatchHost(Join("", texts));
                if (!joined.Success) joined = MatchHost(Join("/", texts));
                if (joined.Success)
                    yield return new CodeHit { kind = CodeKind.SuspiciousHost, what = "分けて書いた文字をつなぐと: " + joined.Value, strong = true, line = hits.FirstOrDefault(h => h.kind == CodeKind.Host)?.line ?? 0 };
            }
        }
    }
}
