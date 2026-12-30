using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Roseu7.ImportGuard
{
    /// <summary>
    /// C#のソースを字句に分け、どのメソッドの中で何を使っているかを読む。
    /// 配布サイズと起動の遅れを避けるためRoslynは使わず、型の解決はusingと名前の照合で済ませる。
    /// </summary>
    sealed class ScriptReader
    {
        // 極端に深い入れ子でスタックがあふれるとUnityごと落ちるので、その前に止める
        const int MaxDepth = 100;
        int lexWork = 16000000;
        const int MaxTokens = 600000;

        [Flags]
        enum Role : byte { Invoker = 1, Loader = 2, Maker = 4, Receiver = 8, ApiType = 16, Keyword = 32 }

        struct Token
        {
            /// <summary>i=識別子 s=文字列 c=文字 n=数値 p=記号</summary>
            public char Kind;
            public Role Usage;
            public int Line;
            public string Text;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool Is(string punctuation) => Kind == 'p' && Text[0] == punctuation[0] &&
                (punctuation.Length == 1 ? Text.Length == 1 : Text == punctuation);
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool IsWord(string word) => Kind == 'i' && Text == word;
        }

        public static void Read(byte[] bytes, FileReport report)
        {
            var source = CodeInspector.DecodeText(bytes, out var ascii, out var direct);
            if (!ascii)
            {
                foreach (var c in source)
                    if (c >= '\u202A' && c <= '\u202E' || c >= '\u2066' && c <= '\u2069')
                    {
                        report.unread.Add("画面の見た目と実際の順番を変える特殊な文字が入っています");
                        break;
                    }
            }
            // 長いコメントや無効な分岐では、入力の長さに比べて字句が少ないことがある。
            // 読み込み時に文字バッファも必要だった場合は、字句配列まで先行確保しない。
            var tokens = new List<Token>(direct ? Math.Min(8192, source.Length / 8) : 0);
            report.Attempt(() => new ScriptReader().Lex(source, 0, source.Length, 1, tokens, 0));
            // 長いコメントが大半なら、ソース全体でなく残った字句から連結の候補を調べる。
            var plus = tokens.Count < source.Length / 64 ? tokens.Exists(t => t.Is("+")) : source.IndexOf('+') >= 0;
            if (plus) Fold(tokens, report);
            new Parser(tokens, report).Run();
        }

        void Lex(string s, int i, int stop, int line, List<Token> tokens, int depth)
        {
            // #elseなどの字句は別に集めて最後に足す。途中で止まっても捨てない
            var detached = new List<Token>();
            try { Lex(s, i, stop, line, tokens, detached, depth); }
            finally
            {
                for (var k = 0; k < detached.Count; k++)
                    if (!detached[k].Is("{") && !detached[k].Is("}")) tokens.Add(detached[k]);
            }
        }

        void Lex(string s, int i, int stop, int line, List<Token> tokens, List<Token> detached, int depth)
        {
            if (depth > MaxDepth) throw new InspectionLimitException("入れ子の深さ");
            if ((lexWork -= stop - i) < 0) throw new InspectionLimitException("式の読み取り量");
            var branches = new Stack<(int Before, bool Later, bool Detached, bool Done)>();
            var braces = 0;
            var main = tokens;
            void Add(char kind, string text) => tokens.Add(new Token { Kind = kind, Text = text, Line = line });
            while (i < stop)
            {
                if (main.Count + detached.Count >= MaxTokens) throw new InspectionLimitException("字句数");
                var c = s[i];
                if (c == '\n') { line++; i++; continue; }
                if (char.IsWhiteSpace(c) || c == '\uFEFF') { i++; continue; }
                if (c == '/' && i + 1 < stop && s[i + 1] == '/') { while (i < stop && !IsNewLine(s[i])) i++; continue; }
                if (c == '/' && i + 1 < stop && s[i + 1] == '*')
                {
                    var end = s.IndexOf("*/", i + 2, stop - i - 2, StringComparison.Ordinal);
                    end = end < 0 ? stop : end + 2;
                    for (; i < end; i++) if (s[i] == '\n') line++;
                    continue;
                }
                if (c == '#')
                {
                    // どの分岐がコンパイルされるかは設定しだいなので、#if falseのように必ず外れるもの以外はすべて読む。
                    // 分岐ごとにブロックの始まりだけが書かれていると括弧の数が合わなくなるので、その場合の2つ目以降は、構造から外して末尾で読む
                    var directive = Directive(s, i, stop);
                    var head = i;
                    while (i < stop && !IsNewLine(s[i])) i++;
                    if (branches.Count > MaxDepth) throw new InspectionLimitException("入れ子の深さ");
                    var dead = false;
                    if (directive == "if" || (directive == "else" || directive == "elif") && branches.Count > 0)
                    {
                        var known = directive == "else" ? true : Constant(s.Substring(head, i - head), directive);
                        if (directive == "if")
                        {
                            dead = known == false;
                            branches.Push((braces, false, false, known == true));
                        }
                        else
                        {
                            var branch = branches.Pop();
                            dead = branch.Done || known == false;
                            // 読まない分岐は括弧の数に影響しない
                            branches.Push(dead ? branch : (branch.Before, true, branch.Later ? branch.Detached : braces != branch.Before, known == true));
                        }
                    }
                    else if (directive == "endif" && branches.Count > 0) branches.Pop();
                    tokens = branches.Any(x => x.Detached) ? detached : main;
                    if (dead) i = SkipBranch(s, i, stop, ref line);
                    continue;
                }
                // 字句として現れた括弧だけを数える。コメントとリテラルの中はここを通らない。
                if (tokens == main && (c == '{' || c == '}')) braces += c == '{' ? 1 : -1;
                var quote = i;
                while (quote < stop && (s[quote] == '$' || s[quote] == '@'))
                    if (++quote - i > 256) throw new InspectionLimitException("文字列の接頭辞の長さ");
                if (quote < stop && s[quote] == '"')
                {
                    var marks = s.Substring(i, quote - i);
                    i = ReadString(s, quote + 1, stop, marks.Contains("@"), marks.Contains("$"), ref line, tokens, depth);
                    continue;
                }
                if (c == '\'')
                {
                    var end = SkipChar(s, i, stop);
                    Add('c', Unescape(s.Substring(i + 1, Math.Max(0, end - i - 2))));
                    i = end;
                    continue;
                }
                if (char.IsLetter(c) || c == '_' || c == '@' || c == '\\')
                {
                    var start = i++;
                    while (i < stop && (char.IsLetterOrDigit(s[i]) || s[i] == '_' || s[i] == '\\' || s[i] > 127 && IsNamePart(s[i]))) i++;
                    // Process、Proc\u0065ss、@Processは、コンパイラには同じ名前
                    if (s[start] == '@') start++;
                    var word = i == start + 1 && s[start] < 128 ? Symbols[s[start]] : s.Substring(start, i - start);
                    if (word.IndexOf('\\') >= 0) word = Unescape(word);
                    foreach (var x in word)
                        if (x > 127) { word = Regex.Replace(word, @"\p{Cf}", ""); break; }
                    if (word.Length > 0) Add('i', word);
                    continue;
                }
                if (char.IsDigit(c))
                {
                    var start = i++;
                    while (i < stop && (char.IsLetterOrDigit(s[i]) || s[i] == '_' || s[i] == '.' && i + 1 < stop && char.IsDigit(s[i + 1]))) i++;
                    Add('n', i == start + 1 && c < 128 ? Symbols[c] : s.Substring(start, i - start));
                    continue;
                }
                i++;
                var next = i < stop ? s[i] : '\0';
                if (c == '=' && (next == '>' || next == '=')) { Add('p', next == '>' ? "=>" : "=="); i++; }
                else if ((c == '<' || c == '>' || c == '!') && next == '=') { Add('p', c == '<' ? "<=" : c == '>' ? ">=" : "!="); i++; }
                // global::System、process?.Start()、process!.Start()は、どれも「.」でつながっているのと同じ
                else if (c == ':' && next == ':') { Add('p', "."); i++; }
                else if (c == '?' && next == '.' && !(i + 1 < stop && char.IsDigit(s[i + 1]))) { Add('p', "."); i++; }
                else if (c != '!' || next != '.') Add('p', c < 128 ? Symbols[c] : c.ToString());
            }
        }

        // 記号は同じ文字列を使い回す。字句の半分以上を占める
        static readonly string[] Symbols = Enumerable.Range(0, 128).Select(c => string.Intern(((char)c).ToString())).ToArray();

        static bool IsNamePart(char c)
        {
            var category = char.GetUnicodeCategory(c);
            return category == UnicodeCategory.Format || category == UnicodeCategory.NonSpacingMark || category == UnicodeCategory.SpacingCombiningMark || category == UnicodeCategory.ConnectorPunctuation;
        }

        // C#では、これらの文字でも行コメントや指示の行が終わる
        static bool IsNewLine(char c) => c == '\n' || c == '\r' || c == '\u0085' || c == '\u2028' || c == '\u2029';

        /// <summary>定義に関係なく決まる条件ならその値。シンボルを含むものは、定義しだいなのでnull</summary>
        static bool? Constant(string line, string directive)
        {
            var text = line.Substring(line.IndexOf(directive, StringComparison.Ordinal) + directive.Length);
            var comment = text.IndexOf("//", StringComparison.Ordinal);
            if (comment >= 0) text = text.Substring(0, comment);
            // 括弧を1組外すたびに残りの文字列を複製すると、深さの2乗に比例してメモリを使う。
            var condition = text.AsSpan().Trim();
            while (condition.Length > 1 && condition[0] == '(' && condition[condition.Length - 1] == ')')
                condition = condition.Slice(1, condition.Length - 2).Trim();
            text = condition.ToString();
            return text == "false" || text == "!true" ? false : text == "true" || text == "!false" ? true : (bool?)null;
        }

        /// <summary>コンパイルされない分岐を飛ばし、対になる#elif・#else・#endifの位置を返す</summary>
        static int SkipBranch(string s, int i, int stop, ref int line)
        {
            var depth = 0;
            while (i < stop)
            {
                if (s[i] == '\n') line++;
                if (!IsNewLine(s[i++])) continue;
                var at = i;
                while (at < stop && !IsNewLine(s[at]) && char.IsWhiteSpace(s[at])) at++;
                if (at >= stop || s[at] != '#') continue;
                var directive = Directive(s, at, stop);
                if (directive == "if") depth++;
                else if (depth == 0 && (directive == "elif" || directive == "else" || directive == "endif")) return at;
                else if (directive == "endif") depth--;
            }
            return stop;
        }

        static string Directive(string s, int hash, int stop)
        {
            var i = hash + 1;
            while (i < stop && (s[i] == ' ' || s[i] == '\t')) i++;
            var start = i;
            while (i < stop && char.IsLetter(s[i])) i++;
            return s.Substring(start, i - start);
        }

        static int SkipChar(string s, int i, int stop)
        {
            for (i++; i < stop && s[i] != '\'' && !IsNewLine(s[i]); i++)
                if (s[i] == '\\') i++;
            return Math.Min(i + 1, stop);
        }

        int ReadString(string s, int i, int stop, bool verbatim, bool interpolated, ref int line, List<Token> tokens, int depth)
        {
            if (depth > MaxDepth) throw new InspectionLimitException("入れ子の深さ");
            if (!interpolated && !verbatim)
            {
                var end = i;
                while (end < stop && s[end] != '"' && s[end] != '\\' && !IsNewLine(s[end])) end++;
                if (end == stop || s[end] != '\\')
                {
                    tokens.Add(new Token { Kind = 's', Text = s.Substring(i, end - i), Line = line });
                    return end < stop && s[end] == '"' ? end + 1 : end;
                }
            }
            var text = new StringBuilder();
            List<Token> holes = null;
            var startLine = line;
            while (i < stop)
            {
                var c = s[i];
                var next = i + 1 < stop ? s[i + 1] : '\0';
                if (c == '"')
                {
                    if (!verbatim || next != '"') { i++; break; }
                    text.Append('"');
                    i += 2;
                }
                else if (c == '\\' && !verbatim) { text.Append(c).Append(next); i += 2; }
                else if (interpolated && (c == '{' || c == '}') && next == c) { text.Append(c); i += 2; }
                else if (interpolated && c == '{')
                {
                    // 埋め込まれた式も、普通のコードとして読む
                    var start = i + 1;
                    var holeLine = line;
                    i = SkipHole(s, start, stop, ref line, depth + 1);
                    Lex(s, start, i, holeLine, holes ??= new List<Token>(), depth + 1);
                    i++;
                }
                else
                {
                    if (!verbatim && IsNewLine(c)) break;
                    if (c == '\n') line++;
                    text.Append(c);
                    i++;
                }
            }
            tokens.Add(new Token { Kind = 's', Text = verbatim ? text.ToString() : Unescape(text.ToString()), Line = startLine });
            if (holes?.Count > 0)
            {
                tokens.Add(new Token { Kind = 'p', Text = ",", Line = startLine });
                tokens.AddRange(holes);
            }
            return Math.Min(i, stop);
        }

        int SkipHole(string s, int i, int stop, ref int line, int depth)
        {
            for (var braces = 1; i < stop; i++)
            {
                if (s[i] == '\n') line++;
                else if (s[i] == '\'') i = SkipChar(s, i, stop) - 1;
                else if (s[i] == '"')
                {
                    var before = s.Substring(Math.Max(0, i - 2), Math.Min(2, i));
                    i = ReadString(s, i + 1, stop, before.EndsWith("@", StringComparison.Ordinal) || before == "@$", before.EndsWith("$", StringComparison.Ordinal) || before == "$@", ref line, new List<Token>(), depth) - 1;
                }
                else if (s[i] == '{') braces++;
                else if (s[i] == '}' && --braces == 0) break;
            }
            return i;
        }

        static string Unescape(string s) => !s.Contains("\\") ? s : Regex.Replace(s, @"\\(u[0-9a-fA-F]{4}|U[0-9a-fA-F]{8}|x[0-9a-fA-F]{1,4}|.)", m =>
        {
            var e = m.Groups[1].Value;
            if (e.Length == 1) return e switch { "n" => "\n", "r" => "\r", "t" => "\t", "0" => "\0", _ => e };
            var code = Convert.ToInt64(e.Substring(1), 16);
            return code < 0x10000 ? ((char)code).ToString() : code <= 0x10FFFF ? char.ConvertFromUtf32((int)code) : "";
        }, RegexOptions.Singleline);

        // "power" + "shell"のように分けた文字列を1つに戻す。定数の名前を挟んでいてもたどる
        static void Fold(List<Token> tokens, FileReport report)
        {
            var constants = new Dictionary<(int, string), string>();
            var parents = new Dictionary<int, int>();
            var scope = 0;
            void Enter(int i)
            {
                if (tokens[i].Is("{")) { parents[i + 1] = scope; scope = i + 1; }
                else if (tokens[i].Is("}") && scope != 0) scope = parents[scope];
            }
            for (var i = 0; i + 3 < tokens.Count; i++)
            {
                Enter(i);
                if ((tokens[i].IsWord("string") || tokens[i].IsWord("String") || tokens[i].IsWord("var")) && tokens[i + 1].Kind == 'i' && tokens[i + 2].Is("=") && tokens[i + 3].Kind == 's')
                    constants[(scope, tokens[i + 1].Text)] = tokens[i + 3].Text;
            }
            scope = 0;
            string Value(int at)
            {
                if (at >= tokens.Count) return null;
                if (tokens[at].Kind == 's' || tokens[at].Kind == 'c') return tokens[at].Text;
                if (tokens[at].Kind != 'i' || at > 0 && tokens[at - 1].Is(".") || at + 1 < tokens.Count && (tokens[at + 1].Is(".") || tokens[at + 1].Is("("))) return null;
                for (int block = scope, depth = 0; depth <= MaxDepth; depth++)
                {
                    if (constants.TryGetValue((block, tokens[at].Text), out var v)) return v;
                    if (block == 0) break;
                    block = parents[block];
                }
                return null;
            }
            // 畳んだ後の字句数は増えない。まだ読んでいない字句を上書きせず、元のリストに詰める。
            var written = 0;
            var remaining = 8 * 1024 * 1024;
            for (var i = 0; i < tokens.Count; i++)
            {
                Enter(i);
                var first = remaining > 0 && i + 2 < tokens.Count && tokens[i + 1].Is("+") ? Value(i) : null;
                if (first == null || Value(i + 2) == null)
                {
                    if (written != i) tokens[written] = tokens[i];
                    written++;
                    continue;
                }
                remaining -= first.Length;
                var text = new StringBuilder(first);
                var line = tokens[i].Line;
                while (i + 2 < tokens.Count && tokens[i + 1].Is("+") && Value(i + 2) is string next)
                {
                    // 同じ定数を何度も足してメモリを使い切らせる細工を止める
                    if ((remaining -= next.Length) < 0) break;
                    text.Append(next);
                    i += 2;
                }
                tokens[written++] = new Token { Kind = 's', Text = text.ToString(), Line = line };
            }
            if (remaining <= 0) report.Stop(new InspectionLimitException("定数の展開量").Message);
            tokens.RemoveRange(written, tokens.Count - written);
        }

        sealed class Parser
        {
            static readonly HashSet<string> TypeWords = new HashSet<string> { "class", "struct", "interface", "record" };
            static readonly HashSet<string> Keywords = new HashSet<string>((
                "abstract as bool break byte case catch char checked class const continue decimal default delegate do double else enum event explicit extern false finally fixed float for foreach goto if implicit in int interface internal is lock long namespace new null object operator out override params private protected public readonly ref return sbyte sealed short sizeof stackalloc static string struct switch throw true try typeof uint ulong unchecked unsafe ushort using virtual void volatile while var async await partial where yield").Split(' '));

            static readonly HashSet<string> BuiltIn = new HashSet<string>("bool byte char decimal double float int long object sbyte short string uint ulong ushort".Split(' '));

            readonly List<Token> t;
            readonly FileReport report;
            // 開き括弧には正の閉じ位置、閉じ括弧には開き位置のビット反転を入れる。0は未対応。
            readonly int[] pairs;
            readonly HashSet<string> opened = new HashSet<string>();
            readonly HashSet<string> staticTypes = new HashSet<string>();
            readonly Dictionary<string, string> aliases = new Dictionary<string, string>();
            readonly Dictionary<(int Block, string Name), int> locals = new Dictionary<(int, string), int>();
            readonly HashSet<string> variableNames = new HashSet<string>();
            readonly Dictionary<(string Type, string Name), int> fields = new Dictionary<(string, string), int>();
            readonly Dictionary<int, HashSet<string>> variables = new Dictionary<int, HashSet<string>>();
            readonly Dictionary<int, HashSet<(string Type, CodeRules.Api Api)>> variableApis = new Dictionary<int, HashSet<(string, CodeRules.Api)>>();
            readonly HashSet<int> qualifiedApis = new HashSet<int>();
            readonly HashSet<int> elementSlots = new HashSet<int>();
            readonly HashSet<int> dynamicSlots = new HashSet<int>();
            readonly Dictionary<int, (string Owner, string Name)> sources = new Dictionary<int, (string, string)>();
            readonly Dictionary<int, CodeMember> declarations = new Dictionary<int, CodeMember>();
            readonly Dictionary<int, int> parents = new Dictionary<int, int>();
            readonly int[] blocks;
            readonly CodeMember[] owner;
            readonly List<(CodeType Type, int At)> baseNames = new List<(CodeType, int)>();
            readonly List<(int Start, int End, CodeMember Member)> ranges = new List<(int, int, CodeMember)>();

            public Parser(List<Token> tokens, FileReport report)
            {
                t = tokens;
                blocks = new int[t.Count];
                owner = new CodeMember[t.Count];
                this.report = report;
                pairs = new int[t.Count];
                var open = new Stack<int>();
                for (var i = 0; i < t.Count; i++)
                {
                    var token = t[i];
                    if (token.Kind == 'i')
                    {
                        if (Roles.TryGetValue(token.Text, out token.Usage)) t[i] = token;
                        continue;
                    }
                    if (token.Kind != 'p' || token.Text.Length != 1) continue;
                    var c = token.Text[0];
                    if (c == '{' || c == '(' || c == '[') open.Push(i);
                    else if (c == '}' || c == ')' || c == ']')
                    {
                        var expected = c == '}' ? '{' : c == ')' ? '(' : '[';
                        // 数の合わない小さい括弧は、外側の波括弧を閉じるところで捨てる
                        while (open.Count > 0 && expected == '{' && t[open.Peek()].Text[0] != expected) open.Pop();
                        if (open.Count > 0 && t[open.Peek()].Text[0] == expected)
                        {
                            var at = open.Pop();
                            pairs[i] = ~at;
                            pairs[at] = i;
                        }
                    }
                }
            }

            int Opening(int i) => pairs[i] < 0 ? ~pairs[i] : -1;
            int Closing(int i) => pairs[i] > 0 ? pairs[i] : t.Count;

            const int StageWork = 24000000;
            int work;

            // 前の段階で処理量を使い切らせて、後の段階を丸ごと飛ばさせる細工が効かないよう、段階ごとに上限を設ける
            void Stage(Action action)
            {
                work = StageWork;
                report.Attempt(action);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            Token At(int i)
            {
                if (--work < 0) throw new InspectionLimitException("構文の照合量");
                return i >= 0 && i < t.Count ? t[i] : new Token { Kind = 'e', Text = "" };
            }

            int Close(int i, int end) => Math.Min(Closing(i), end);

            public void Run()
            {
                var skip = new bool[t.Count];
                Stage(() => ReadUsings(skip));
                if ((long)staticTypes.Count * t.Count > 2000000)
                {
                    report.Stop(new InspectionLimitException("静的メンバーの照合量").Message);
                    staticTypes.RemoveWhere(s => !CodeRules.ApiByType.TryGetValue(LastPart(s), out var apis) || apis.All(a => a.Namespace + "." + LastPart(s) != s));
                }
                Stage(() => Scope(0, t.Count, null, 0));
                foreach (var (start, end, member) in ranges)
                {
                    var block = -start - 1;
                    for (var i = start; i < end; i++)
                    {
                        owner[i] = member;
                        blocks[i] = block;
                        if (t[i].Is("{")) { parents[i + 1] = block; block = i + 1; }
                        else if (t[i].Is("}") && block > 0) block = parents[block];
                    }
                }
                Stage(() => { for (var i = 0; i < t.Count; i++) Variable(i); });
                Stage(() =>
                {
                    foreach (var (type, at) in baseNames)
                    foreach (var (name, api) in Apis(at).Where(a => a.Api.Matches(".ctor")))
                        report.members.Add(new CodeMember { type = type.name, name = ".ctor", hits = { new CodeHit { kind = api.Kind, what = name + "を継承", line = t[at].Line } } });
                });

                // 構造を読み違えても見落とさないよう、どのメンバーにも入らなかった字句はファイル全体の分として読む
                var rest = new CodeMember { type = "", name = "" };
                var seen = new Dictionary<CodeMember, (List<string> Texts, HashSet<string> Refs)>();
                var uncertain = new HashSet<CodeMember>();
                Stage(() =>
                {
                    for (var i = 0; i < t.Count; i++)
                        if (IsShortNew(i) && NewTarget(i) < 0) uncertain.Add(owner[i] ?? rest);
                });
                Stage(() => { for (var i = 0; i < t.Count; i++) i = Use(i); });
                foreach (var pair in seen)
                {
                    pair.Key.refs = pair.Value.Refs.ToList();
                    pair.Key.hits = CodeRules.Finish(pair.Key.hits, pair.Value.Texts, report);
                }
                if (rest.hits.Count > 0)
                {
                    rest.refs.Clear();
                    report.members.Add(rest);
                }

                // 読み終えた最後の字句の位置を返す
                int Use(int i)
                {
                    if (skip[i] || t[i].Kind == 'p') return i;
                    var member = owner[i] ?? rest;
                    if (!seen.TryGetValue(member, out var found)) seen[member] = found = (new List<string>(), new HashSet<string>());
                    if (t[i].Kind == 's')
                    {
                        var text = t[i].Text;
                        found.Texts.Add(text);
                        report.Collect(member.hits, CodeRules.TextHits(text, t[i].Line));
                    }
                    else if (t[i].Kind == 'i')
                    {
                        // nameof内の名前をAPIの使用やメソッド呼び出しと取り違えない。
                        if (t[i].IsWord("nameof") && At(i + 1).Is("(") && !At(i - 1).Is("."))
                        {
                            var end = i + 2;
                            while (At(end).Kind == 'i' && At(end + 1).Is(".")) end += 2;
                            if (At(end).Kind == 'i' && At(end + 1).Is(")"))
                                return end + 1;
                        }
                        var target = IsShortNew(i) ? NewTarget(i) : -1;
                        if (target >= 0)
                        {
                            foreach (var type in variables[target]) AddRef(found.Refs, type + ":.ctor");
                            foreach (var (type, api) in VariableApis(target).Where(a => a.Api.Matches(".ctor"))) Report(api, type, ".ctor", i, member, !qualifiedApis.Contains(target));
                        }
                        var unknownNew = uncertain.Contains(member);
                        Identifier(i, member, unknownNew, found.Refs);
                        if ((t[i].Usage & Role.Keyword) == 0) Reference(i, found.Refs, unknownNew);
                    }
                    else return Sequence(i, member);
                    return i;
                }
            }

            void ReadUsings(bool[] skip)
            {
                for (var i = 0; i < t.Count; i++)
                {
                    if (t[i].IsWord("namespace"))
                    {
                        // 外側の名前空間の型は、usingなしで使える
                        var name = Dotted(i + 1, out _);
                        if (name.Length > 4096) throw new InspectionLimitException("名前空間の長さ");
                        for (var dot = name.Length; dot > 0; dot = name.LastIndexOf('.', dot - 1)) opened.Add(name.Substring(0, dot));
                        continue;
                    }
                    if (!t[i].IsWord("using") || At(i + 1).Is("(")) continue;
                    var at = i + 1;
                    var isStatic = At(at).IsWord("static");
                    if (isStatic) at++;
                    string alias = null;
                    if (At(at).Kind == 'i' && At(at + 1).Is("=")) { alias = At(at).Text; at += 2; }
                    var target = Dotted(at, out var end);
                    if (target.StartsWith("global.", StringComparison.Ordinal)) target = target.Substring(7);
                    if (target.Length == 0 || !At(end).Is(";")) continue;
                    if (alias != null) aliases[alias] = target;
                    else if (isStatic) staticTypes.Add(target);
                    else if (opened.Add(target))
                    {
                        if (report.imports.Count < 256 && target.Length <= 4096) report.imports.Add(target);
                        else report.Stop(new InspectionLimitException("名前空間の照合量").Message);
                    }
                    for (var k = i; k <= end; k++) skip[k] = true;
                }
            }

            int DottedEnd(int i)
            {
                while (At(i).Kind == 'i' && At(i + 1).Is(".") && At(i + 2).Kind == 'i') i += 2;
                return At(i).Kind == 'i' ? i + 1 : i;
            }

            string Dotted(int i, out int end)
            {
                end = DottedEnd(i);
                return end == i ? "" : QualifiedName(i, end - 1);
            }

            bool IsShortNew(int i)
            {
                if (!t[i].IsWord("new") || !At(i + 1).Is("(")) return false;
                if (!At(i + 2).Is(")") || !At(i - 1).Is(":") && !At(i - 1).Is(",")) return true;
                // 「where T : class, new()」は型引数の制約
                var k = i - 1;
                while (At(k).Kind == 'i' && !t[k].IsWord("where") || At(k).Is(",") || At(k).Is(".") || At(k).Is(":") || At(k).Is("<") || At(k).Is(">") || At(k).Is("?")) k--;
                return !At(k).IsWord("where");
            }

            int Slot(int i)
            {
                if (i < 0 || i >= t.Count) return -1;
                var name = t[i].Text;
                if (!variableNames.Contains(name)) return -1;
                if (!At(i - 1).Is("."))
                {
                    var block = blocks[i];
                    for (var depth = 0; depth <= MaxDepth; depth++)
                    {
                        if (locals.TryGetValue((block, name), out var slot)) return slot;
                        if (block <= 0) break;
                        block = parents[block];
                    }
                }
                var type = owner[i]?.type ?? "";
                if (At(i - 1).Is(".") && !At(i - 2).IsWord("this")) type = At(i - 2).Text;
                return fields.TryGetValue((type, name), out var field) ? field : -1;
            }

            int NewTarget(int i)
            {
                if (!At(i - 1).Is("=")) return -1;
                var at = i - 2;
                while (At(at).Is("?")) at--;
                if (At(at).Is("}")) at = Opening(at) - 1; // { get; } = new()
                if (At(at).Kind != 'i' || At(at - 1).Is(".") && !At(at - 2).IsWord("this")) return -1;
                var slot = Slot(at);
                return variables.ContainsKey(slot) ? slot : -1;
            }

            // 「型 名前」と「var 名前 = new 型(」の形から、変数やプロパティの型を覚える
            void Variable(int i)
            {
                if (t[i].Kind != 'i' || (t[i].Usage & Role.Keyword) != 0) return;
                var after = At(i + 1);
                var declaration = declarations.TryGetValue(i, out var member);
                if (!declaration && !after.Is("=") && !after.Is(";") && !after.Is(",") && !after.Is(")") && !after.Is("{") && !after.Is("=>") && !after.Is("&") && !after.IsWord("in")) return;
                string type = null;
                var apiAt = -1;
                var element = false;
                var last = At(i - 1).Is("?") ? i - 2 : i - 1;
                var before = At(last);
                if (before.IsWord("var"))
                {
                    if (after.Is("=") || after.IsWord("in")) apiAt = ValueType(i + 2);
                    if (after.Is("=") && At(i + 2).IsWord("new") && At(i + 3).Kind == 'i')
                    {
                        type = LastPart(Dotted(i + 3, out var end));
                        if (IsList(type) && At(end).Is("<"))
                        {
                            var argument = DottedEnd(end + 1);
                            if (At(argument).Is(">")) { element = true; apiAt = argument - 1; }
                        }
                    }
                }
                else if (before.Kind == 'i' && ((before.Usage & Role.Keyword) == 0 || BuiltIn.Contains(before.Text)))
                {
                    type = before.Text;
                    apiAt = last;
                }
                else if (before.Is("]") && At(last - 1).Is("["))
                {
                    type = "[]";
                    apiAt = last - 2;
                    element = true;
                }
                else if (before.Is(">"))
                {
                    var k = last;
                    for (var nest = 0; k >= 0 && k > last - 60; k--)
                    {
                        if (t[k].Is(">")) nest++;
                        else if (t[k].Is("<") && --nest == 0) break;
                        else if (t[k].Is(";") || t[k].Is("{")) return;
                    }
                    if (At(k - 1).Kind == 'i')
                    {
                        type = At(k - 1).Text;
                        if (IsList(type))
                        {
                            element = true;
                            apiAt = last - 1;
                        }
                    }
                }
                if (type == null && !before.IsWord("var")) return;
                variableNames.Add(t[i].Text);
                var slot = i;
                if (declaration)
                {
                    if (!after.Is("(")) fields[(member.type, t[i].Text)] = i;
                }
                else
                {
                    var key = (blocks[i], t[i].Text);
                    if (locals.TryGetValue(key, out var prior)) slot = prior;
                    else locals[key] = i;
                }
                if (element) elementSlots.Add(slot);
                if (apiAt >= 0) RememberApis(slot, apiAt);
                if (before.IsWord("var") && after.Is("=") && At(i + 2).Kind == 'i' && !At(i + 2).IsWord("new"))
                {
                    var source = i + 2;
                    if (At(source + 1).Is(".") && At(source + 2).Kind == 'i') source += 2;
                    sources[slot] = Source(source);
                }
                if (type == "dynamic") dynamicSlots.Add(slot);
                if (type == null || type == "dynamic") return; // 何が入っているか分からない
                if (!variables.TryGetValue(slot, out var set)) variables[slot] = set = new HashSet<string>();
                if (set.Count < 512) set.Add(Resolve(type));
                else if (!set.Contains(Resolve(type))) report.Stop(new InspectionLimitException("同名変数の型の候補数").Message);
            }

            static bool IsList(string type) => type == "List" || type == "IList" || type == "IReadOnlyList";

            void RememberApis(int variable, int type)
            {
                foreach (var api in Apis(type))
                {
                    if (!variableApis.TryGetValue(variable, out var set)) variableApis[variable] = set = new HashSet<(string, CodeRules.Api)>();
                    set.Add(api);
                    if (At(type - 1).Is(".") || aliases.ContainsKey(t[type].Text)) qualifiedApis.Add(variable);
                    if (declarations.TryGetValue(variable, out var member))
                    {
                        member.valueName = t[variable].Text;
                        member.valueType = api.Api.Namespace + "." + api.Type;
                        member.element = elementSlots.Contains(variable);
                        member.qualified = qualifiedApis.Contains(variable);
                    }
                }
            }

            IEnumerable<(string Type, CodeRules.Api Api)> VariableApis(int slot) =>
                variableApis.TryGetValue(slot, out var set) ? set : Enumerable.Empty<(string, CodeRules.Api)>();

            /// <summary>式の値の型が書かれている位置。分からなければ-1</summary>
            int ValueType(int i)
            {
                for (var k = i; k < i + 200 && At(k).Kind != 'e' && !At(k).Is(";"); k++)
                    if (At(k).IsWord("as")) return DottedEnd(k + 1) - 1;
                if (At(i).Is("(")) return Closing(i) - 1; // キャスト
                var isNew = At(i).IsWord("new");
                var end = DottedEnd(isNew ? i + 1 : i);
                if (!isNew && At(end).Is("<"))
                {
                    var argument = DottedEnd(end + 1); // Make<Process>()
                    if (At(argument).Is(">") && At(argument + 1).Is("(")) return argument - 1;
                }
                // Process.GetCurrentProcess()のように、型が持つメソッドで得た値は、その型とみなす
                return isNew ? end - 1 : At(end).Is("(") ? end - 3 : -1;
            }

            /// <summary>「.」の左側の値が持つ、調べる対象のAPI</summary>
            IEnumerable<(string Type, CodeRules.Api Api)> ReceiverApis(int i)
            {
                if (At(i).Is("]")) return VariableApis(Slot(Opening(i) - 1));
                if (At(i).Kind == 'i')
                {
                    var slot = Slot(i);
                    return elementSlots.Contains(slot) ? Enumerable.Empty<(string, CodeRules.Api)>() : VariableApis(slot);
                }
                if (!At(i).Is(")") || Opening(i) < 0) return Enumerable.Empty<(string, CodeRules.Api)>();
                var open = Opening(i);
                if (At(open - 1).Kind == 'i' && IsNew(open - 1)) return Apis(open - 1);
                if (At(open - 1).Kind == 'i' && (t[open - 1].Usage & Role.Keyword) == 0) return At(open - 2).Is(".") ? Apis(open - 3) : Enumerable.Empty<(string, CodeRules.Api)>();
                if (At(open - 1).Is(">")) return Apis(open - 2);
                if (At(open + 1).Is("(")) return Apis(Closing(open + 1) - 1);
                return At(NameStart(i - 1) - 1).IsWord("as") ? Apis(i - 1) : Enumerable.Empty<(string, CodeRules.Api)>();
            }

            (string Owner, string Name) Source(int at)
            {
                var type = owner[at]?.type ?? "";
                if (At(at - 1).Is(".") && !At(at - 2).IsWord("this"))
                {
                    var slot = Slot(at - 2);
                    type = variables.TryGetValue(slot, out var known) && known.Count == 1 ? known.First() : At(at - 2).Text;
                }
                return (type, t[at].Text);
            }

            void Scope(int i, int end, CodeType type, int depth, string ns = "")
            {
                if (depth > MaxDepth) throw new InspectionLimitException("入れ子の深さ");
                var typeName = type == null ? "" : LastPart(type.name);
                while (i < end)
                {
                    if (t[i].Is(";") || t[i].Is("}")) { i++; continue; }
                    var start = i;
                    var attributes = new List<string>();
                    while (i < end && t[i].Is("["))
                    {
                        var close = Close(i, end);
                        Attributes(i + 1, close, attributes);
                        i = close + 1;
                    }
                    // 宣言の頭を、本体か初期値か終わりまで読む
                    var head = i;
                    var typeWord = -1;
                    var isNamespace = false;
                    while (i < end && !t[i].Is("{") && !t[i].Is(";") && !t[i].Is("=") && !t[i].Is("=>"))
                    {
                        if (t[i].IsWord("namespace")) isNamespace = true;
                        // 「where T : class」のclassは宣言ではない
                        if (typeWord < 0 && t[i].Kind == 'i' && TypeWords.Contains(t[i].Text) && At(i + 1).Kind == 'i' && !At(i - 1).Is(":") && !At(i - 1).Is(",")) typeWord = i;
                        i = t[i].Is("(") || t[i].Is("[") ? Close(i, end) + 1 : i + 1;
                    }
                    if (i > end) i = end;
                    if (isNamespace || typeWord >= 0)
                    {
                        CodeType info = null;
                        if (typeWord >= 0)
                        {
                            if (TypeWords.Contains(At(typeWord + 1).Text)) typeWord++; // record struct
                            var prefix = type?.name ?? ns;
                            var simple = At(typeWord + 1).Text;
                            info = new CodeType { name = prefix.Length == 0 ? simple : prefix + "." + simple, outer = type?.name, attributes = attributes };
                            if (info.name.Length > 4096) throw new InspectionLimitException("型名の長さ");
                            Bases(typeWord + 2, i, info);
                            report.types.Add(info);
                        }
                        var inner = ns;
                        if (isNamespace) inner = (ns.Length == 0 ? "" : ns + ".") + Dotted(head + 1, out _);
                        if (i < end && t[i].Is("{"))
                        {
                            var close = Close(i, end);
                            Scope(i + 1, close, info, depth + 1, inner);
                            i = close + 1;
                        }
                        else if (isNamespace) ns = inner;
                        continue;
                    }
                    if (type == null) { i = i < end && t[i].Is("{") ? Close(i, end) + 1 : i + 1; continue; }
                    var member = new CodeMember { type = type.name, attributes = attributes };
                    var body = i;
                    i = MemberEnd(i, end);
                    member.name = MemberName(head, i, typeName);
                    for (var k = head; k < body; k++)
                    {
                        if (t[k].Is("(")) { if (k > head) declarations[k - 1] = member; break; }
                        if (k == body - 1 && t[k].Kind == 'i') declarations[k] = member;
                    }
                    // 閉じない属性で宣言の先頭が範囲を越えたときは、従来どおり未読にする。
                    if (head > i) throw new ArgumentOutOfRangeException(nameof(head));
                    for (var k = head; k < i; k++)
                    {
                        if (!t[k].Is("(") || !At(k + 1).IsWord("this")) continue;
                        member.extension = true;
                        break;
                    }
                    report.members.Add(member);
                    var bodyEnd = body < end && t[body].Is("{") ? Close(body, end) + 1 : end;
                    if (bodyEnd >= i || !t[bodyEnd].Is("=")) { ranges.Add((start, i, member)); continue; }
                    // 「{ get; } = 値;」の値は、プロパティを読むときではなく、フィールドの初期値と同じときに動く
                    if (head > body) throw new ArgumentOutOfRangeException(nameof(head));
                    var initializer = ".ctor";
                    for (var k = head; k < body; k++)
                        if (t[k].IsWord("static")) { initializer = ".cctor"; break; }
                    var initial = new CodeMember { type = type.name, name = initializer };
                    report.members.Add(initial);
                    ranges.Add((start, bodyEnd, member));
                    ranges.Add((bodyEnd, i, initial));
                }
            }

            int MemberEnd(int i, int end)
            {
                while (i < end)
                {
                    if (t[i].Is(";")) return i + 1;
                    var body = t[i].Is("{") && !At(i - 1).Is("=") && !At(i - 1).Is("=>") && !At(i - 1).Is("]") && !At(i - 1).IsWord("switch");
                    i = t[i].Is("{") || t[i].Is("(") || t[i].Is("[") ? Close(i, end) + 1 : i + 1;
                    // 「{ get; } = 値;」や「= new X { … };」は、閉じ括弧のあとも同じメンバーが続く
                    if (body && !At(i).Is("=") && !At(i).Is(";") && !At(i).Is(".") && !At(i).Is(")") && !At(i).Is(",")) break;
                }
                return Math.Min(i, end);
            }

            string MemberName(int i, int end, string type)
            {
                var isStatic = false;
                var tilde = false;
                var last = "";
                for (; i < end; i++)
                {
                    if (t[i].IsWord("static") || t[i].IsWord("const")) isStatic = true;
                    else if (t[i].Is("~")) tilde = true;
                    else if (t[i].IsWord("operator")) return CallGraph.Operator;
                    else if (t[i].Is("=") || t[i].Is(";")) return isStatic ? ".cctor" : ".ctor"; // フィールドの初期値は、型や値を作るときに動く
                    else if (t[i].Is("{") || t[i].Is("=>")) return last;
                    else if (t[i].Is("["))
                    {
                        if (last == "this") return "this[]";
                        i = Close(i, end);
                    }
                    else if (t[i].Is("("))
                    {
                        if (last.Length == 0 || Keywords.Contains(last)) { i = Close(i, end); continue; } // 戻り値のタプル
                        return last != type ? last : tilde ? "~" + type : isStatic ? ".cctor" : ".ctor";
                    }
                    else if (t[i].Is("<"))
                    {
                        for (var nest = 0; i < end; i++)
                        {
                            if (t[i].Is("<")) nest++;
                            else if (t[i].Is(">") && --nest == 0) break;
                        }
                    }
                    else if (t[i].Kind == 'i') last = t[i].Text;
                }
                return last;
            }

            string Resolve(string name) => aliases.TryGetValue(name, out var full) ? LastPart(full) : name;

            static string LastPart(string name) => name.Substring(name.LastIndexOf('.') + 1);

            void Attributes(int i, int end, List<string> result)
            {
                while (i < end)
                {
                    if (At(i).Kind == 'i' && At(i + 1).Is(":")) i += 2;
                    var name = Resolve(LastPart(Dotted(i, out i)));
                    if (name.EndsWith("Attribute", StringComparison.Ordinal) && name.Length > 9) name = name.Substring(0, name.Length - 9);
                    if (name.Length > 0) result.Add(name);
                    while (i < end && !At(i).Is(",")) i = t[i].Is("(") ? Close(i, end) + 1 : i + 1;
                    i++;
                }
            }

            void Bases(int i, int end, CodeType type)
            {
                while (i < end && !t[i].Is(":") && !t[i].IsWord("where")) i = t[i].Is("(") ? Close(i, end) + 1 : i + 1;
                if (i >= end || t[i].IsWord("where")) return;
                var nest = 0;
                for (i++; i < end; i++)
                {
                    if (nest == 0 && t[i].IsWord("where")) return;
                    if (nest == 0 && t[i].Kind == 'i')
                    {
                        type.bases.Add(Resolve(LastPart(Dotted(i, out var next))));
                        baseNames.Add((type, next - 1));
                        i = next - 1;
                    }
                    else if (t[i].Is("<") || t[i].Is("(")) nest++;
                    else if (t[i].Is(">") || t[i].Is(")")) nest--;
                }
            }

            int remainingRefs = 500000, remainingRefChars = 16000000;
            void AddRef(HashSet<string> refs, string value)
            {
                // 呼び出し先を追えなくなっても、使っているAPIは最後まで読む
                if (remainingRefs > 0 && remainingRefChars >= value.Length)
                {
                    remainingRefs--;
                    remainingRefChars -= value.Length;
                    refs.Add(value);
                }
                else report.Stop(new InspectionLimitException("参照の総量").Message);
            }

            void Reference(int i, HashSet<string> refs, bool unknownNew)
            {
                var name = t[i].Text;
                var after = At(i + 1);
                if (after.Is(")") && IsTypeOf(i))
                {
                    if (CallGraph.Makers.Contains(At(NameStart(i) - 4).Text)) AddRef(refs, Resolve(name) + ":.ctor");
                    return;
                }
                if (!after.Is("."))
                {
                    var generic = Generic(i, out _);
                    if (generic >= 0) AddRef(refs, Resolve(name) + ":<" + Resolve(t[generic].Text));
                    if (IsNew(i) || unknownNew && !after.Is("(") && !after.Is("=") && !after.Is(";")) AddRef(refs, Resolve(name) + ":.ctor");
                    if (IsNew(i)) return;
                }
                // 型名から静的メンバーを参照しても、インスタンスは生成されない。
                if (At(i + 1).Is(".") && !At(i - 1).Is("."))
                {
                    AddRef(refs, Resolve(name) + ":.cctor");
                    return;
                }
                if (!At(i - 1).Is("."))
                {
                    AddRef(refs, Resolve(name));
                    foreach (var s in staticTypes) AddRef(refs, LastPart(s) + "." + name);
                    return;
                }
                var receiver = At(i - 2).Kind == 'i' ? At(i - 2).Text : "";
                if (variables.TryGetValue(Slot(i - 2), out var known))
                {
                    foreach (var type in known) AddRef(refs, type + ":" + name);
                    return;
                }
                if (receiver.Length != 0 && At(i - 3).Is(".") && At(i - 4).Kind == 'i')
                {
                    var start = NameStart(i - 2);
                    var qualified = QualifiedName(start, i - 2);
                    if (qualified.StartsWith("global.", StringComparison.Ordinal)) qualified = qualified.Substring(7);
                    AddRef(refs, qualified + "." + name);
                    return;
                }
                // オブジェクトのプロパティを経由する場合は、型不明の同名メソッドにまで広げない。
                if (!after.Is(".") || receiver.Length > 0 && char.IsUpper(receiver[0])) AddRef(refs, Resolve(receiver) + "." + name);
            }

            /// <summary>型引数なら、それを受け取る型やメソッドの名前の位置。違えば-1</summary>
            int Generic(int i, out int end)
            {
                static bool Inside(Token x) => x.Kind == 'i' || x.Is(",") || x.Is(".") || x.Is("?") || x.Is("[") || x.Is("]") || x.Is("<") || x.Is(">");
                end = -1;
                // 右側の最初の字句で失敗する場合は、修飾名や左側の型引数を走査しない。
                if (i + 1 >= t.Count || !Inside(t[i + 1])) return -1;
                var start = NameStart(i) - 1;
                for (int k = start, nest = 0; ; k--)
                {
                    if (k < start - 60 || !Inside(At(k))) return -1;
                    if (t[k].Is(">")) nest++;
                    else if (t[k].Is("<") && nest-- == 0) { start = k - 1; break; }
                }
                for (int k = i + 1, nest = 0; ; k++)
                {
                    if (k > i + 60 || !Inside(At(k))) return -1;
                    if (t[k].Is("<")) nest++;
                    else if (t[k].Is(">") && nest-- == 0) { end = k; break; }
                }
                return At(start).Kind == 'i' ? start : -1;
            }

            string QualifiedName(int start, int last)
            {
                if (start == last) return t[start].Text;
                if (start + 2 == last) return t[start].Text + "." + t[last].Text;
                var name = new StringBuilder(t[start].Text);
                for (var k = start + 2; k <= last; k += 2) name.Append('.').Append(t[k].Text);
                return name.ToString();
            }

            /// <summary>調べる対象のAPIを持つ外部の型の名前なら、そのAPI</summary>
            IEnumerable<(string Type, CodeRules.Api Api)> Apis(int i)
            {
                if (At(i).Kind != 'i') yield break;
                var name = t[i].Text;
                var afterDot = At(i - 1).Is(".");
                string full = null;
                if (!afterDot && aliases.TryGetValue(name, out full)) name = LastPart(full);
                if (!CodeRules.ApiByType.TryGetValue(name, out var apis)) yield break;
                foreach (var api in apis)
                {
                    bool inScope;
                    if (full != null) inScope = full == api.Namespace + "." + name;
                    else if (!afterDot) inScope = opened.Contains(api.Namespace);
                    else
                    {
                        var start = NameStart(i);
                        if (start == i) continue;
                        var ns = QualifiedName(start, i - 2);
                        if (ns.StartsWith("global.", StringComparison.Ordinal)) ns = ns.Substring(7);
                        else if (aliases.TryGetValue(t[start].Text, out var alias)) ns = alias + ns.Substring(t[start].Text.Length);
                        inScope = ns == api.Namespace || api.Namespace.EndsWith("." + ns, StringComparison.Ordinal) &&
                            opened.Contains(api.Namespace.Substring(0, api.Namespace.Length - ns.Length - 1));
                    }
                    if (inScope) yield return (name, api);
                }
            }

            // 同じ名前が複数の役割を持つことがある。書かれたファイルの別名やusingは含めない。
            static readonly Dictionary<string, Role> Roles = IndexRoles();

            static Dictionary<string, Role> IndexRoles()
            {
                var roles = new Dictionary<string, Role>();
                void Register(IEnumerable<string> names, Role role)
                {
                    foreach (var name in names)
                    {
                        roles.TryGetValue(name, out var current);
                        roles[name] = current | role;
                    }
                }
                Register(CodeRules.Invokers, Role.Invoker);
                Register(CallGraph.Loaders, Role.Loader);
                Register(CallGraph.Makers, Role.Maker);
                Register(CodeRules.ApiByType.Values.SelectMany(list => list)
                    .Where(a => a.Members != null).SelectMany(a => a.Members), Role.Receiver);
                Register(CodeRules.ApiByType.Keys, Role.ApiType);
                Register(Keywords, Role.Keyword);
                return roles;
            }

            void Deferred(int i, CodeMember member)
            {
                var at = i - 2;
                var element = At(at).Is("]");
                if (element) at = Opening(at) - 1;
                var call = At(at).Is(")");
                if (call) at = Opening(at) - 1;
                if (At(at).Kind != 'i' || IsNew(at)) return;
                var slot = Slot(at);
                if (!sources.TryGetValue(slot, out var src))
                {
                    if (slot >= 0 && !call) return;
                    src = Source(at);
                }
                if (remainingRefs <= 0 || remainingRefChars < src.Owner.Length + src.Name.Length + t[i].Text.Length)
                {
                    report.Stop(new InspectionLimitException("参照の総量").Message);
                    return;
                }
                remainingRefs--;
                remainingRefChars -= src.Owner.Length + src.Name.Length + t[i].Text.Length;
                member.receivers ??= new List<ReceiverUse>();
                member.receivers.Add(new ReceiverUse { owner = src.Owner, source = src.Name, method = t[i].Text, line = t[i].Line, element = element });
            }

            string ExpandedName(int start, int last)
            {
                var name = QualifiedName(start, last);
                if (name.StartsWith("global.", StringComparison.Ordinal)) return name.Substring(7);
                return aliases.TryGetValue(t[start].Text, out var alias) ? alias + name.Substring(t[start].Text.Length) : name;
            }

            bool MatchesType(int i, string owner)
            {
                if (At(i).Kind != 'i') return false;
                var name = ExpandedName(NameStart(i), i);
                return name == LastPart(owner) || CodeRules.MatchesOwner(name, owner);
            }

            // 型定義には型引数を含めない。外側の型だけを生成対象とし、名前空間は照合まで残す。
            string TypeArgument(int start, out int end)
            {
                end = DottedEnd(start);
                if (end == start) return "";
                var name = ExpandedName(start, end - 1);
                if (At(end).Is("<"))
                {
                    int depth = 0;
                    do
                    {
                        var token = At(end++);
                        if (token.Is("<")) depth++;
                        else if (token.Is(">")) depth--;
                        else if (end > t.Count || token.Is(";") || token.Is("{") || token.Is("}")) return "";
                        if (depth > MaxDepth) throw new InspectionLimitException("入れ子の深さ");
                    } while (depth > 0);
                }
                return name;
            }

            int XmlConstructor(int i)
            {
                int ctor;
                if (At(i).Is(")")) ctor = Opening(i) - 1;
                else
                {
                    var slot = Slot(i);
                    if (slot < 0 || !At(slot + 1).Is("=") || !At(slot + 2).IsWord("new")) return -1;
                    ctor = DottedEnd(slot + 3) - 1;
                }
                return MatchesType(ctor, CodeRules.XmlSerializer) && IsNew(ctor) ? ctor : -1;
            }

            void Loads(int i, HashSet<string> refs, bool loader, CodeRules.TypeUse use)
            {
                var type = "";
                var open = i + 1;
                if (At(open).Is("<"))
                {
                    type = TypeArgument(open + 1, out var end);
                    if (type.Length == 0 || !At(end).Is(">")) return;
                    open = end + 1;
                }
                if (!At(open).Is("(")) return;
                // あとから行うキャストは、読み込みそのものを絞らない
                var close = Close(open, t.Count);
                for (var k = open + 1; k < close && type.Length == 0; k++)
                    if (At(k).IsWord("typeof") && At(k + 1).Is("("))
                    {
                        var candidate = TypeArgument(k + 2, out var end);
                        if (end == Close(k + 1, close)) type = candidate;
                    }
                if (use == CodeRules.TypeUse.Load)
                {
                    if (loader || type.Length > 0) AddRef(refs, "@" + type);
                }
                else if (type.Length > 0) AddRef(refs, type + (use == CodeRules.TypeUse.Initialize ? ":.cctor" : ":.ctor"));
            }

            string MessageName(int start, out int end)
            {
                end = start + 1;
                if (At(start).Kind == 's') return At(start).Text;
                if (!At(start).IsWord("nameof") || !At(start + 1).Is("(")) return null;
                end = Closing(start + 1) + 1;
                return At(end - 2).Text;
            }

            // GetMethod("Run")のように名前を文字列で渡す呼び出しも、呼び出し先としてたどる
            void Named(int i, HashSet<string> refs, CodeMember member)
            {
                var type = "";
                var close = Close(i + 1, t.Count);
                if (CodeRules.IsMessage(t[i].Text))
                {
                    // メッセージ名は第1引数だけ。変数の初期値は候補に残すが、呼び出し時の値は確定できない。
                    var first = i + 2;
                    if (first >= close) return;
                    var candidate = MessageName(first, out var end);
                    if (candidate == null || end != close && !At(end).Is(","))
                    {
                        member.hits.Add(new CodeHit { kind = CodeKind.Reflection, what = t[i].Text, line = t[i].Line, reviewOnAdd = true });
                        var slot = Slot(first);
                        if (slot < 0 || !At(slot + 1).Is("=")) return;
                        candidate = MessageName(slot + 2, out end);
                        if (!At(end).Is(";")) return;
                    }
                    if (!string.IsNullOrEmpty(candidate) && candidate.Length <= 512) AddRef(refs, "\"" + candidate);
                    return;
                }
                if (At(i - 1).Is(".") && At(i - 2).Is(")") && Opening(i - 2) > 0 && At(Opening(i - 2) - 1).IsWord("typeof")) type = Resolve(At(i - 3).Text);
                for (var k = i + 2; k < close; k++)
                {
                    if (At(k).IsWord("typeof") && At(k + 1).Is("(") && t[i].Text == "CreateDelegate") { type = Resolve(At(Close(k + 1, close) - 1).Text); k = Close(k + 1, close); continue; }
                    string text = null;
                    if (t[k].Kind == 's') text = t[k].Text;
                    else if (t[k].IsWord("nameof") && At(k + 1).Is("(")) { k = Close(k + 1, close); text = At(k - 1).Text; }
                    if (string.IsNullOrEmpty(text) || text.Length > 512) continue;
                    text = CodeRules.NameIn(text);
                    AddRef(refs, type.Length > 0 ? type + ":" + text : "\"" + text);
                }
            }

            // 一覧を読むだけのエディタ拡張は多い。Invokeの対象が一覧の要素か、そこから得たvarのときだけ知らせる。
            string ReflectedMethod(int at)
            {
                // 選択・添字・代入をさかのぼる。CreateDelegateなど、別の値を返す呼び出しでは止める。
                for (var depth = 0; depth < 8; depth++)
                {
                    if (At(at).Is("]")) at = Opening(at) - 1;
                    if (At(at).Is(")"))
                    {
                        var method = Opening(at) - 1;
                        if (At(method).Is(">") && At(method - 2).Is("<")) method -= 3;
                        if (!At(method - 1).Is(".")) return null;
                        var name = t[method].Text;
                        if (name is "GetMethods" or "GetMembers" or "GetConstructors" or "GetMethod" or "GetConstructor") return name;
                        if (!(name is "First" or "FirstOrDefault" or "Single" or "SingleOrDefault" or "Where" or "OfType" or "Cast")) return null;
                        at = method - 2;
                        continue;
                    }
                    var slot = Slot(at);
                    if (slot < 1 || slot >= at || !At(slot - 1).IsWord("var") || !At(slot + 1).Is("=") && !At(slot + 1).IsWord("in")) return null;
                    var end = slot + 2;
                    for (; end < at && end < slot + 202; end++)
                    {
                        if (At(end).Is(";") || t[end].Is(",") || t[end].Is(")") || t[end].Is("{")) break;
                        if (t[end].Is("(") || t[end].Is("[")) end = Closing(end);
                    }
                    if (end >= at || end >= slot + 202) return null;
                    at = end - 1;
                }
                return null;
            }

            void Identifier(int i, CodeMember member, bool unknownNew, HashSet<string> refs)
            {
                var name = t[i].Text;
                var line = t[i].Line;
                var afterDot = At(i - 1).Is(".");
                if (name == "DllImport" || name == "DllImportAttribute")
                {
                    if (At(i + 1).Is("(")) Native(i, member);
                    return;
                }
                if (name == "ServerCertificateValidationCallback" || name == "ServerCertificateCustomValidationCallback")
                    member.hits.Add(new CodeHit { kind = CodeKind.Network, what = "通信相手の証明書の確認を変える", line = line, strong = true });
                var role = t[i].Usage;
                if ((role & Role.Invoker) != 0 && At(i + 1).Is("(")) Named(i, refs, member);
                // Atは参照するたびに構文の照合量を消費する。名前の分類で短絡する前に、
                // この位置で従来どおり直前の記号と、必要な場合はその前の型名まで照合する。
                var receiver = At(i - 1).Is(".") ? At(i - 2).Text : "";
                var loader = (role & Role.Loader) != 0 || CallGraph.IsResourceLoad(receiver, name);
                if (loader || (role & Role.Maker) != 0) Loads(i, refs, loader, CodeRules.TypeUse.Load);
                else if (CodeRules.TypedCalls.TryGetValue(name, out var call))
                {
                    if (afterDot ? MatchesType(i - 2, call.Owner) : staticTypes.Contains(call.Owner))
                        Loads(i, refs, false, call.Use);
                    else if (name == "Deserialize" && afterDot && At(i + 1).Is("("))
                    {
                        // XMLの対象型はDeserializeではなく、シリアライザーの生成時に渡される。
                        var ctor = XmlConstructor(i - 2);
                        if (ctor >= 0) Loads(ctor, refs, false, CodeRules.TypeUse.Construct);
                    }
                }
                if (name == "Combine" && At(i + 1).Is("("))
                {
                    // 分けて書いたパスをつないでから見る
                    var parts = Enumerable.Range(i + 2, Math.Max(0, Close(i + 1, t.Count) - i - 2)).Where(k => t[k].Kind == 's').Select(k => t[k].Text).ToList();
                    if (parts.Count > 1) report.Collect(member.hits, CodeRules.TextHits("/" + string.Join("/", parts), line).Where(h => h.kind != CodeKind.Host));
                }
                if (afterDot && (name == "GetMethod" || name == "InvokeMember" || name == "GetType" && At(i - 2).IsWord("Type"))
                    && At(i + 1).Is("(") && !At(i + 2).Is(")") && !At(i + 2).IsWord("typeof")
                    && (MessageName(i + 2, out var next) == null || !At(next).Is(",") && !At(next).Is(")")))
                    member.hits.Add(new CodeHit { kind = CodeKind.Reflection, what = name, line = line, reviewOnAdd = true });
                if ((dynamicSlots.Count > 0 || afterDot && At(i - 2).Is(")")) && At(i + 1).Is("("))
                {
                    var target = afterDot ? i - 2 : i;
                    var open = At(target).Is(")") ? Opening(target) : -1;
                    if (dynamicSlots.Count > 0 && dynamicSlots.Contains(Slot(target)) ||
                        open >= 0 && At(open + 1).Is("(") && At(open + 2).IsWord("dynamic") && At(open + 3).Is(")"))
                        member.hits.Add(new CodeHit { kind = CodeKind.Reflection, what = afterDot ? "dynamic." + name : "dynamicの呼び出し", line = line, reviewOnAdd = true });
                }
                if (name == "Invoke" && afterDot && At(i + 1).Is("(") && ReflectedMethod(i - 2) is string lookup)
                    member.hits.Add(new CodeHit { kind = CodeKind.Reflection, what = lookup + " → Invoke", line = line, reviewOnAdd = true });

                // using staticした型のメソッドは、型の名前なしで呼べる
                if (!afterDot && At(i + 1).Is("("))
                    foreach (var s in staticTypes)
                    {
                        var dot = s.LastIndexOf('.');
                        var api = dot > 0 ? CodeRules.Find(s.Substring(0, dot), s.Substring(dot + 1), name) : null;
                        if (api != null) Report(api, s.Substring(dot + 1), name, i, member);
                    }

                if (afterDot && (role & Role.Receiver) != 0 && (name != "FileName" && name != "Arguments" || At(i + 1).Is("=")))
                {
                    var before = member.hits.Count;
                    foreach (var (type, api) in ReceiverApis(i - 2))
                        // どのメンバーでも当てはまるAPIは静的な型なので、そこから得た値は別の型
                        if (api.Members != null && api.Matches(name))
                            Report(api, type, name, i, member, At(i - 2).Kind == 'i' && !qualifiedApis.Contains(Slot(i - 2)));
                    if (member.hits.Count == before) Deferred(i, member);
                }
                if ((role & Role.ApiType) == 0 && (aliases.Count == 0 || !aliases.ContainsKey(name))) return;
                foreach (var (type, api) in Apis(i))
                {
                    // typeofで得た型は、別の行でも値を作るのに使える
                    var used = At(i + 1).Is(".") && At(i + 2).Kind == 'i' ? At(i + 2).Text
                        : IsNew(i) || At(i + 1).Is(")") && IsTypeOf(i) || unknownNew && At(i + 1).Kind == 'i' || IsCallArgument(i) ? ".ctor" : null;
                    if (used != null && api.Matches(used)) Report(api, type, used, i, member, !afterDot && !aliases.ContainsKey(name));
                }
            }

            // Activator.CreateInstance<Process>()のように、値を作るメソッドに渡した型引数。
            // FromResult<Process>()のような、値を作らないメソッドのほうが多いので、ほかの型のメソッドは含めない
            bool IsCallArgument(int i)
            {
                var generic = Generic(i, out var end);
                return generic >= 0 && At(end + 1).Is("(") && !IsNew(generic) && (!At(generic - 1).Is(".") || CallGraph.Makers.Contains(t[generic].Text));
            }

            int NameStart(int i)
            {
                while (At(i - 1).Is(".") && At(i - 2).Kind == 'i') i -= 2;
                return i;
            }

            bool IsNew(int i) => At(NameStart(i) - 1).IsWord("new");
            bool IsTypeOf(int i) => At(NameStart(i) - 2).IsWord("typeof");

            static readonly Regex BinaryName = new Regex("byte|data|raw|buffer|payload|base64|decod|decrypt|download|assemblybin|stream", RegexOptions.IgnoreCase);

            void Report(CodeRules.Api api, string type, string used, int i, CodeMember member, bool unqualified = false)
            {
                if (type == "Activator" && used == "CreateInstance")
                {
                    var open = At(i + 1).Is("(") ? i + 1 : i + 3;
                    if (!At(open).Is("(")) return;
                    if (At(open + 1).IsWord("typeof") && At(open + 2).Is("(") && At(Closing(open + 2) + 1).Text is "," or ")") return;
                    if (At(open + 1).Kind == 's' && At(open + 2).Is(",") && At(open + 3).Kind == 's' && At(open + 4).Text is "," or ")") return;
                }
                if (type == "FileStream" || type == "File" && used == "Open")
                {
                    var open = At(i + 1).Is("(") ? i + 1 : i + 3;
                    var end = At(open).Is("(") ? Close(open, t.Count) : open;
                    if (Enumerable.Range(open, end - open).Any(k => t[k].IsWord("FileAccess") && At(k + 1).Is(".") && At(k + 2).IsWord("Read") && !At(k + 3).Is("|"))) return; // 読むだけ
                }
                var strong = api.AlwaysReview(used);
                string path = null;
                if (api.Kind == CodeKind.FileWrite)
                {
                    // 書き出し先が1つの文字列で書かれていれば、同じメソッドのほかの文字列と取り違えない
                    var at = (At(i + 1).Is("(") ? i + 1 : i + 3) + 1;
                    var stop = At(at - 1).Is("(") ? Close(at - 1, t.Count) : at;
                    if (Second.Contains(used)) { while (at < stop && !t[at].Is(",")) at = t[at].Is("(") || t[at].Is("[") || t[at].Is("{") ? Close(at, stop) + 1 : at + 1; at++; }
                    if (at < stop && t[at].Kind == 's' && (at + 1 == stop || At(at + 1).Is(","))) path = t[at].Text;
                }
                if (api.Kind == CodeKind.DynamicCode && used == "Load")
                {
                    var call = At(i + 1).Is("(") ? i + 1 : i + 3;
                    var close = At(call).Is("(") ? Close(call, t.Count) : call;
                    // 名前を直接書いた読み込みは、すでにプロジェクトやUnityにあるものを使うときの書き方
                    if (close == call + 2 && At(call + 1).Kind == 's') return;
                    // 型までは分からないので、バイト列から読み込んでいるかは引数の名前で見分ける
                    strong = Enumerable.Range(call, Math.Max(0, close - call)).Any(k => At(k).Kind == 'i' && BinaryName.IsMatch(At(k).Text));
                }
                member.hits.Add(new CodeHit { kind = api.Kind, what = used == ".ctor" ? type : $"{type}.{used}", line = t[i].Line, strong = strong, unqualifiedType = unqualified ? type : null, target = path });
            }

            static readonly HashSet<string> Second = new HashSet<string> { "Copy", "Move", "Replace", "CopyFileOrDirectory", "MoveFileOrDirectory", "ReplaceFile", "ReplaceDirectory", "MoveAsset", "CopyAsset", "RenameAsset" };

            void Native(int i, CodeMember member)
            {
                var close = Close(i + 1, t.Count);
                var library = "ネイティブDLL";
                var function = "";
                if (At(i + 2).Kind == 's') library = At(i + 2).Text;
                for (var k = i + 1; k < close; k++)
                    if (t[k].IsWord("EntryPoint") && At(k + 1).Is("=") && At(k + 2).Kind == 's') function = At(k + 2).Text;
                for (var k = close; function.Length == 0 && k < t.Count && !t[k].Is(";") && !t[k].Is("{"); k++)
                    if (t[k].IsWord("extern"))
                        for (; function.Length == 0 && k < t.Count && !t[k].Is(";"); k++)
                            if (t[k].Is("(")) function = At(k - 1).Text;
                member.hits.Add(CodeRules.NativeHit(library, function, t[i].Line));
            }

            // 文字や数値を並べて文字列や実行ファイルを作る書き方。並びを値に戻してから同じ規則で見る
            int Sequence(int i, CodeMember member)
            {
                var kind = t[i].Kind;
                var data = new List<byte>();
                var last = i;
                for (var k = i; At(k).Kind == kind; k += 2)
                {
                    int value;
                    if (kind == 'c') value = t[k].Text.Length == 1 ? t[k].Text[0] : -1;
                    else
                    {
                        var s = t[k].Text.Replace("_", "");
                        var hex = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
                        if (!int.TryParse(hex ? s.Substring(2) : s, hex ? NumberStyles.HexNumber : NumberStyles.None, CultureInfo.InvariantCulture, out value)) value = -1;
                    }
                    if (value < 0 || value > 255) break;
                    data.Add((byte)value);
                    last = k;
                    if (!At(k + 1).Is(",")) break;
                }
                if (data.Count >= 6) report.Collect(member.hits, CodeRules.DataHits(data.ToArray(), t[i].Line, "文字コードなどに分けて隠した", 1));
                return last;
            }
        }
    }
}
