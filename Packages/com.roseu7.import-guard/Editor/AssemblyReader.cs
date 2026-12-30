using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;

namespace Roseu7.ImportGuard
{
    /// <summary>
    /// DLLを読み込まずにバイト列のまま読み、メソッドごとの命令から何を呼んでいるかを調べる（形式はECMA-335）。
    /// Assembly.Loadや反射を使うと、それだけで中のコードが動くことがあるため。
    /// </summary>
    sealed class AssemblyReader
    {
        const int TypeRef = 1, TypeDef = 2, Field = 4, MethodDef = 6, MemberRef = 10, ModuleRef = 26, TypeSpec = 27, AssemblyRef = 35, MethodSpec = 43;

        // 列の種類: 2・4=固定長 S・G・B=文字列・GUID・バイト列の位置 t<番号>=表の行 c<名前>=複数の表のどれかの行
        static readonly Dictionary<int, string> Schema = new Dictionary<int, string>
        {
            [0] = "2 S G G G", [1] = "cRS S S", [2] = "4 S S cTDR t4 t6", [3] = "t4", [4] = "2 S B", [5] = "t6", [6] = "4 2 2 S B t8", [7] = "t8", [8] = "2 2 S",
            [9] = "t2 cTDR", [10] = "cMRP S B", [11] = "2 cHC B", [12] = "cHCA cCAT B", [13] = "cHFM B", [14] = "2 cHDS B", [15] = "2 4 t2", [16] = "4 t4", [17] = "B",
            [18] = "t2 t20", [19] = "t20", [20] = "2 S cTDR", [21] = "t2 t23", [22] = "t23", [23] = "2 S B", [24] = "2 t6 cHS", [25] = "t2 cMDR cMDR", [26] = "S", [27] = "B",
            [28] = "2 cMF S t26", [29] = "4 t4", [30] = "4 4", [31] = "4", [32] = "4 2 2 2 2 4 B S S", [33] = "4", [34] = "4 4 4", [35] = "2 2 2 2 4 B S S B", [36] = "4 t35",
            [37] = "4 4 4 t35", [38] = "4 S B", [39] = "4 4 S S cI", [40] = "4 4 S cI", [41] = "t2 t2", [42] = "2 2 cTMD S", [43] = "cMDR B", [44] = "t42 cTDR",
        };

        static readonly Dictionary<string, (int Bits, int[] Tables)> Coded = new Dictionary<string, (int, int[])>
        {
            ["TDR"] = (2, new[] { 2, 1, 27 }), ["HC"] = (2, new[] { 4, 8, 23 }), ["HFM"] = (1, new[] { 4, 8 }), ["HDS"] = (2, new[] { 2, 6, 32 }),
            ["HCA"] = (5, new[] { 6, 4, 1, 2, 8, 9, 10, 0, 14, 23, 20, 17, 26, 27, 32, 35, 38, 39, 40, 42, 44, 43 }),
            ["MRP"] = (3, new[] { 2, 1, 26, 6, 27 }), ["HS"] = (1, new[] { 20, 23 }), ["MDR"] = (1, new[] { 6, 10 }), ["MF"] = (1, new[] { 4, 6 }),
            ["I"] = (2, new[] { 38, 35, 39 }), ["CAT"] = (3, new[] { -1, -1, 6, 10 }), ["RS"] = (2, new[] { 0, 26, 35, 1 }), ["TMD"] = (1, new[] { 2, 6 }),
        };

        static readonly OperandType?[] OneByte = new OperandType?[256];
        static readonly OperandType?[] TwoByte = new OperandType?[256];

        static AssemblyReader()
        {
            foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                var op = (OpCode)field.GetValue(null);
                (op.Size == 1 ? OneByte : TwoByte)[op.Value & 0xFF] = op.OperandType;
            }
        }

        readonly byte[] b;
        readonly FileReport report;
        (uint Rva, uint Size, uint Raw)[] sections;
        int[] rows, tableAt, rowSize;
        int[][] offsets, widths;
        readonly Dictionary<string, (int Start, int Size)> heaps = new Dictionary<string, (int, int)>();
        bool wideStrings, wideGuids, wideBlobs;
        // 同じ領域を何度も参照できるため、ファイルサイズとは別に累積量を制限する。
        public const int DefaultWork = 16000000, DefaultStrings = 250000;
        // 名前と、コードの中の文字列は別に数える。文字列だけで使い切らせて、API呼び出しまで読めなくする細工を防ぐ
        int work, userStrings, nameBytes = 64 * 1024 * 1024, textBytes = 64 * 1024 * 1024;
        void Spend(int count = 1)
        {
            if (count > work)
            {
                work = 0;
                throw new InspectionLimitException("DLLの解析量");
            }
            work -= count;
        }

        AssemblyReader(byte[] bytes, FileReport report, int work, int strings)
        {
            b = bytes;
            this.report = report;
            this.work = work;
            userStrings = strings;
        }

        public static bool IsPe(byte[] b)
        {
            if (b.Length < 64 || b[0] != 'M' || b[1] != 'Z') return false;
            var at = BitConverter.ToInt32(b, 60);
            return at > 0 && at < b.Length - 4 && b[at] == 'P' && b[at + 1] == 'E';
        }

        public static void Read(byte[] bytes, FileReport report, int work = DefaultWork, int strings = DefaultStrings)
        {
            if (!IsPe(bytes))
            {
                report.unread.Add("DLLとして読める形ではありません");
                return;
            }
            report.Attempt(new AssemblyReader(bytes, report, work, strings).Run);
        }

        int U16(int at) => b[at] | b[at + 1] << 8;
        uint U32(int at) => BitConverter.ToUInt32(b, at);
        int I32(int at) => checked((int)U32(at));

        int FileOffset(uint rva)
        {
            Spend(sections.Length);
            foreach (var s in sections)
                if (rva >= s.Rva && rva - s.Rva < s.Size) return checked((int)(rva - s.Rva + s.Raw));
            throw new InvalidDataException();
        }

        string Ascii(int at, int endLimit = int.MaxValue)
        {
            var count = Math.Min(65536, Math.Min(endLimit, b.Length) - at);
            if (count <= 0) throw new InvalidDataException();
            var end = Array.IndexOf(b, (byte)0, at, count);
            if (end < 0) throw new InvalidDataException();
            if ((nameBytes -= end - at) < 0)
            {
                work = 0;
                throw new InspectionLimitException("DLLの名前の総量");
            }
            return Encoding.UTF8.GetString(b, at, end - at);
        }

        void Run()
        {
            var pe = I32(60);
            var optional = pe + 24;
            var wide = U16(optional) == 0x20B;
            var directories = optional + (wide ? 112 : 96);
            var sectionAt = optional + U16(pe + 20);
            var count = U16(pe + 6);
            if (count > 1024) throw new InspectionLimitException("PEのセクション数");
            sections = new (uint, uint, uint)[count];
            for (var i = 0; i < sections.Length; i++, sectionAt += 40)
                sections[i] = (U32(sectionAt + 12), Math.Max(U32(sectionAt + 8), U32(sectionAt + 16)), U32(sectionAt + 20));
            var directoryCount = U32(optional + (wide ? 108 : 92));
            var cli = directoryCount > 14 ? U32(directories + 14 * 8) : 0;
            // C++/CLIは管理コードとネイティブコードが同居するので、どちらも調べる
            if (cli == 0 || (U32(FileOffset(cli) + 16) & 1) == 0)
            {
                report.unread.Add(cli == 0 ? "ネイティブDLLなので、呼び出しているWindowsの機能の一覧だけを見ました" : "ネイティブコードが混ざっていて、その部分は読めません");
                if (directoryCount > 1 && U32(directories + 8) != 0) report.Attempt(() => ReadImports(U32(directories + 8), wide));
            }
            if (cli != 0) ReadManaged(FileOffset(cli));
        }

        void ReadImports(uint directory, bool wide)
        {
            var hits = new List<CodeHit>();
            for (var at = FileOffset(directory); U32(at + 12) != 0; at += 20)
            {
                var library = Ascii(FileOffset(U32(at + 12)));
                var lower = library.ToLowerInvariant();
                if (lower == "wininet.dll" || lower == "winhttp.dll" || lower == "ws2_32.dll" || lower == "wsock32.dll" || lower == "urlmon.dll")
                    hits.Add(new CodeHit { kind = CodeKind.Network, what = library });
                var names = U32(at) != 0 ? U32(at) : U32(at + 16);
                for (var entry = FileOffset(names);; entry += wide ? 8 : 4)
                {
                    Spend();
                    if (hits.Count > 50000) throw new InspectionLimitException("インポートの検出件数");
                    var value = wide ? BitConverter.ToUInt64(b, entry) : U32(entry);
                    if (value == 0) break;
                    if (value >> (wide ? 63 : 31) != 0) continue;
                    var function = Ascii(FileOffset((uint)value) + 2);
                    // VirtualAllocなどはC++の標準ライブラリが使うので、ほぼすべてのDLLに入っている
                    if (function.StartsWith("RegSetValue", StringComparison.Ordinal) || function.StartsWith("RegCreateKey", StringComparison.Ordinal)) hits.Add(new CodeHit { kind = CodeKind.Registry, what = function });
                    else if (function != "VirtualAlloc" && function != "VirtualProtect" && CodeRules.IsDangerousNative(function)) hits.Add(CodeRules.NativeHit(library, function, 0));
                }
            }
            foreach (var hit in hits) report.Add(hit);
        }

        void ReadMetadata(int root)
        {
            if (U32(root) != 0x424A5342) throw new InvalidDataException();
            var at = checked(root + 16 + I32(root + 12));
            var count = U16(at + 2);
            at += 4;
            for (var i = 0; i < count; i++)
            {
                var name = Ascii(at + 8);
                var start = checked(root + I32(at));
                var size = I32(at + 4);
                if (start + (long)size > b.Length) throw new InvalidDataException();
                heaps[name == "#-" ? "#~" : name] = (start, size);
                at += 8 + (name.Length / 4 + 1) * 4;
            }
            var tables = heaps["#~"].Start;
            var tablesEnd = tables + heaps["#~"].Size;
            wideStrings = (b[tables + 6] & 1) != 0;
            wideGuids = (b[tables + 6] & 2) != 0;
            wideBlobs = (b[tables + 6] & 4) != 0;
            var valid = BitConverter.ToUInt64(b, tables + 8);
            // ネイティブDLLはこの表を使わない。マネージドのメタデータを読む場合だけ確保する。
            rows = new int[64];
            tableAt = new int[64];
            offsets = new int[64][];
            widths = new int[64][];
            rowSize = new int[64];
            at = tables + 24;
            for (var i = 0; i < 64; i++)
                if ((valid >> i & 1) != 0) { rows[i] = I32(at); at += 4; }
            if ((b[tables + 6] & 0x40) != 0) at += 4;
            for (var i = 0; i < 64; i++)
            {
                if (rows[i] == 0) continue;
                if (!Schema.TryGetValue(i, out var schema)) throw new InvalidDataException();
                widths[i] = schema.Split(' ').Select(Width).ToArray();
                offsets[i] = new int[widths[i].Length];
                for (var c = 1; c < widths[i].Length; c++) offsets[i][c] = offsets[i][c - 1] + widths[i][c - 1];
                rowSize[i] = widths[i].Sum();
                tableAt[i] = at;
                if (at + (long)rows[i] * rowSize[i] > tablesEnd) throw new InvalidDataException();
                if (rows[i] > 1000000 || i == TypeDef && rows[i] > 100000 || i == MethodDef && rows[i] > 250000)
                    throw new InspectionLimitException("DLLのメタデータ行数");
                at += rows[i] * rowSize[i];
            }
        }

        int Width(string column)
        {
            switch (column[0])
            {
                case '2': return 2;
                case '4': return 4;
                case 'S': return wideStrings ? 4 : 2;
                case 'G': return wideGuids ? 4 : 2;
                case 'B': return wideBlobs ? 4 : 2;
                case 't': return rows[int.Parse(column.Substring(1))] < 0x10000 ? 2 : 4;
                default:
                    var (bits, tables) = Coded[column.Substring(1)];
                    return tables.All(x => x < 0 || rows[x] < 1 << 16 - bits) ? 2 : 4;
            }
        }

        // 行番号は1から始まる
        int Cell(int table, int row, int column)
        {
            if (row < 1 || row > rows[table]) throw new InvalidDataException();
            var at = tableAt[table] + (row - 1) * rowSize[table] + offsets[table][column];
            return widths[table][column] == 2 ? U16(at) : I32(at);
        }

        (int Table, int Row) CodedCell(int table, int row, int column, string coded)
        {
            var value = Cell(table, row, column);
            var (bits, tables) = Coded[coded];
            var tag = value & (1 << bits) - 1;
            return (tag < tables.Length ? tables[tag] : -1, value >> bits);
        }

        // オフセットはこのDLLの#Strings内でのみ有効。名前の予算は初回のデコード時に消費する。
        readonly Dictionary<int, string> namesByOffset = new Dictionary<int, string>();
        (int Start, int Size) stringHeap;
        string Text(int table, int row, int column)
        {
            // #Stringsがない場合も、元と同じ最初の参照時に同じ例外を返す。
            if (stringHeap.Size == 0) stringHeap = heaps["#Strings"];
            var (start, size) = stringHeap;
            var offset = Cell(table, row, column);
            if (namesByOffset.TryGetValue(offset, out var name)) return name;
            name = Ascii(checked(start + offset), start + size);
            if (namesByOffset.Count < 65536) namesByOffset.Add(offset, name);
            return name;
        }

        (int Start, int Length) Blob(string heap, int at)
        {
            var (start, size) = heaps[heap];
            if ((uint)at >= size) throw new InvalidDataException();
            at += start;
            var length = Compressed(ref at);
            if (at + (long)length > start + size) throw new InvalidDataException();
            return (at, length);
        }

        int Compressed(ref int at)
        {
            int c = b[at++];
            if ((c & 0x80) == 0) return c;
            if ((c & 0x40) == 0) return (c & 0x3F) << 8 | b[at++];
            if ((c & 0x20) != 0) throw new InvalidDataException();
            at += 3;
            return (c & 0x1F) << 24 | b[at - 3] << 16 | b[at - 2] << 8 | b[at - 1];
        }

        static string Plain(string name)
        {
            var tick = name.IndexOf('`');
            return tick > 0 ? name.Substring(0, tick) : name;
        }

        (string Ns, string Name, int Def) TypeName(int table, int row)
        {
            if (row == 0) return ("", "", 0);
            if (table == TypeRef) return (Text(TypeRef, row, 2), Plain(Text(TypeRef, row, 1)), 0);
            if (table == TypeDef) return (Text(TypeDef, row, 2), Plain(Text(TypeDef, row, 1)), row);
            if (table != TypeSpec) return ("", "", 0);
            // List<T>のような組み立てた型は、元の型の名前だけを見る
            var (at, length) = Blob("#Blob", Cell(TypeSpec, row, 0));
            if (length == 0) throw new InvalidDataException();
            if (b[at] != 0x15) return ("", "", 0);
            return TypeDefinition(at, at + length);
        }

        (string Ns, string Name, int Def) TypeDefinition(int at, int end)
        {
            // GENERICINSTの先頭にあるCLASS/VALUETYPEだけを読む。型引数自体は生成されない。
            var generic = b[at] == 0x15;
            if (generic) at++;
            if (at >= end || b[at] != 0x12 && b[at] != 0x11) return ("", "", 0);
            at++;
            if (at >= end) throw new InvalidDataException();
            var value = Compressed(ref at);
            if (at > end || generic && at >= end) throw new InvalidDataException();
            var tables = Coded["TDR"].Tables;
            return (value & 3) < 2 ? TypeName(tables[value & 3], value >> 2) : ("", "", 0);
        }

        readonly Dictionary<int, List<int>> children = new Dictionary<int, List<int>>();
        readonly Dictionary<int, List<int>> implementations = new Dictionary<int, List<int>>();
        readonly Dictionary<int, List<int>> dispatch = new Dictionary<int, List<int>>();
        readonly Dictionary<(int, string), List<int>> methods = new Dictionary<(int, string), List<int>>();
        int[] typeOf, parentType, fieldOwner;
        string[] methodNames;
        // 同じ参照や文字列は何度も出てくるので、調べた結果を行番号や位置ごとに覚える
        int[][] initializers, implied, localRefs;
        bool[] quietRefs;
        string[] outsideRefs;
        readonly HashSet<int> quietTexts = new HashSet<int>();
        readonly Dictionary<int, string> textsByOffset = new Dictionary<int, string>();

        void ReadManaged(int cli)
        {
            ReadMetadata(FileOffset(U32(cli + 8)));
            typeOf = new int[rows[MethodDef] + 1];
            parentType = new int[rows[TypeDef] + 1];
            fieldOwner = new int[rows[Field] + 1];
            methodNames = new string[rows[MethodDef] + 1];
            initializers = new int[rows[TypeDef] + 1][];
            implied = new int[rows[TypeDef] + 1][];
            localRefs = new int[rows[MemberRef] + 1][];
            quietRefs = new bool[rows[MemberRef] + 1];
            outsideRefs = new string[rows[MemberRef] + 1];
            report.standardName = rows[32] > 0 && IsStandard(Text(32, 1, 7));
            var types = new CodeType[rows[TypeDef] + 1];
            for (var i = 1; i <= rows[TypeDef]; i++)
            {
                types[i] = new CodeType { name = Plain(Text(TypeDef, i, 1)) };
                var (table, row) = CodedCell(TypeDef, i, 3, "TDR");
                if (row != 0)
                {
                    var parent = TypeName(table, row);
                    types[i].bases.Add(parent.Name);
                    parentType[i] = parent.Def;
                    if (parent.Def != 0) Append(children, parent.Def, i);
                }
                var last = i < rows[TypeDef] ? Cell(TypeDef, i + 1, 5) : rows[MethodDef] + 1;
                var first = Cell(TypeDef, i, 5);
                if (first < 1 || first > last || last > typeOf.Length) throw new InvalidDataException();
                for (var m = first; m < last; m++) typeOf[m] = i;
            }
            for (var i = 1; i <= rows[9]; i++)
            {
                var (table, row) = CodedCell(9, i, 1, "TDR");
                var contract = TypeName(table, row);
                var impl = Cell(9, i, 0);
                types[impl].bases.Add(contract.Name);
                if (contract.Def != 0) Append(children, contract.Def, impl);
            }
            var outer = new int[types.Length];
            for (var i = 1; i <= rows[41]; i++) outer[Cell(41, i, 0)] = Cell(41, i, 1);

            var members = new CodeMember[rows[MethodDef] + 1];
            for (var i = 1; i < members.Length; i++)
            {
                var name = Text(MethodDef, i, 3);
                methodNames[i] = name;
                members[i] = new CodeMember { type = types[typeOf[i]]?.name ?? "", name = name, resolved = true, index = i };
                Append(methods, (typeOf[i], name), i);
            }
            // 明示的な実装は宣言と名前が異なるため、MethodImplの対応を優先する。
            for (var i = 1; i <= rows[25]; i++)
            {
                var (bt, body) = CodedCell(25, i, 1, "MDR");
                var (dt, declaration) = CodedCell(25, i, 2, "MDR");
                foreach (var d in LocalMethods(dt, declaration))
                    foreach (var m in LocalMethods(bt, body)) { Spend(); Append(implementations, d, m); }
            }
            report.Attempt(() => ReadAttributes(types, members, typeOf));
            var calls = new List<int>[members.Length];

            for (var i = 1; i <= rows[28]; i++)
            {
                var (table, row) = CodedCell(28, i, 1, "MF");
                if (table == MethodDef && row > 0 && row < members.Length)
                    members[row].hits.Add(CodeRules.NativeHit(Text(ModuleRef, Cell(28, i, 3), 0), Text(28, i, 2), 0));
            }
            var scratch = new MethodScratch();
            var broken = 0;
            var budgetReported = false;
            for (var i = 1; i < members.Length; i++)
            {
                calls[i] = new List<int>();
                var rva = (uint)Cell(MethodDef, i, 0);
                if (rva == 0) continue;
                // ちょうど使い切った場合は、未読の本体が残っているときだけ知らせる。
                if (work == 0)
                {
                    if (!budgetReported) report.Stop(new InspectionLimitException("DLLの解析量").Message);
                    budgetReported = true;
                    continue;
                }
                try { ReadBody(FileOffset(rva), members[i], calls[i], types, scratch); }
                catch (Exception e) when (e is InvalidDataException || e is IndexOutOfRangeException || e is ArgumentException || e is OverflowException) { broken++; }
                catch (InspectionLimitException e) { report.Stop(e.Message); }
            }
            if (broken > 0) report.Stop($"{broken}個のメソッドの中身を読めませんでした（難読化されているかもしれません）");
            var odd = types.Skip(2).Count(x => x.name.Any(c => c < ' ' || c >= '\u200B' && c <= '\u200F' || c >= '\uE000' && c <= '\uF8FF'));
            if (odd > 5 && odd * 3 > types.Length) report.unread.Add("型の名前が読めない文字に変えられています（難読化されています）");
            report.Attempt(() => ReadData(cli));

            var graph = new CallGraph(types.Skip(1), members.Skip(1).ToList(), m => calls[m.index].Select(c => members[c]));
            if (graph.Stopped != null) report.Stop(graph.Stopped);
            foreach (var m in members.Skip(1).Where(m => m.hits.Count > 0)) (m.trigger, m.route) = graph.Find(m);
            var placed = new int[members.Length];
            for (var i = 1; i < members.Length; i++)
            {
                var m = members[i];
                if (m.hits.Count == 0) continue;
                // コンパイラが作った型の名前は、元のクラスとメソッドの名前に戻して見せる
                var type = typeOf[i];
                var nesting = 0;
                while (type > 0 && types[type].name.StartsWith("<", StringComparison.Ordinal) && outer[type] > 0)
                {
                    if (++nesting > 256) break; // 表示する名前を決めるだけなので、途中の型の名前で済ませる
                    if (!m.name.StartsWith("<", StringComparison.Ordinal) && types[type].name.IndexOf('>') > 1) m.name = types[type].name;
                    type = outer[type];
                }
                m.type = types[type]?.name ?? m.type;
                var end = m.name.IndexOf('>');
                if (m.name.StartsWith("<", StringComparison.Ordinal) && end > 1) m.name = m.name.Substring(1, end - 1);
                placed[i] = report.members.Count;
                report.members.Add(m);
            }
            report.Attempt(() => Link(types, members, calls, placed, graph.Reached.ToDictionary(r => r.Member, r => r.Trigger)));
            foreach (var m in members.Skip(1))
            {
                m.attributes.Clear();
                m.refs.Clear();
            }
        }

        const int MaxLinks = 100000;

        /// <summary>検出のあるメソッドか、ほかのファイルを呼ぶメソッドに届く呼び出しだけを残す。同じ保留のほかのファイルと、あとでつなぐため</summary>
        void Link(CodeType[] types, CodeMember[] members, List<int>[] calls, int[] placed, Dictionary<CodeMember, CodeTrigger> triggers)
        {
            var at = new Dictionary<int, int>();
            var order = new List<int>();
            void Keep(int m)
            {
                if (at.ContainsKey(m)) return;
                if (order.Count >= MaxLinks) throw new InspectionLimitException("スクリプトとの照合量");
                at.Add(m, order.Count);
                order.Add(m);
            }
            for (var i = 1; i < members.Length; i++)
                if (members[i].hits.Count > 0 && members[i].trigger != CodeTrigger.OnAdd) Keep(i);
            var callers = new List<int>[members.Length];
            for (var i = 1; i < members.Length; i++)
                foreach (var c in calls[i]) (callers[c] ??= new List<int>()).Add(i);
            void KeepCallers(int from)
            {
                for (var i = from; i < order.Count; i++)
                    if (callers[order[i]] != null) foreach (var c in callers[order[i]]) Keep(c);
            }
            KeepCallers(0);
            var reaching = order.Count; // ここまでは、このDLLの検出に届く
            for (var i = 1; i < members.Length; i++) if (members[i].refs.Count > 0) Keep(i);
            KeepCallers(reaching);

            var links = new List<CodeLink>(order.Count);
            foreach (var m in order)
            {
                var link = new CodeLink
                {
                    type = types[typeOf[m]]?.name ?? "", name = ShortName(methodNames[m]), extension = members[m].attributes.Contains("Extension"),
                    member = members[m].hits.Count > 0 && members[m].trigger != CodeTrigger.OnAdd ? placed[m] : -1,
                    trigger = triggers.TryGetValue(members[m], out var trigger) ? trigger : CodeTrigger.Unknown,
                };
                foreach (var c in calls[m])
                    if (at.TryGetValue(c, out var index)) link.to.Add(index);
                link.refs.AddRange(members[m].refs);
                links.Add(link);
            }

            // 継承したメソッドは派生型の名前で、実装は基底型やインターフェースの名前で呼ばれることもある
            var parents = new Dictionary<int, List<int>>();
            foreach (var pair in children) foreach (var child in pair.Value) Append(parents, child, pair.Key);
            var steps = 4000000;
            var named = new Dictionary<(int, string), CodeLink>();
            void Related(int m, int index, Dictionary<int, List<int>> map, bool declared)
            {
                if (!map.ContainsKey(typeOf[m])) return;
                var seen = new HashSet<int> { typeOf[m] };
                var queue = new Queue<int>();
                queue.Enqueue(typeOf[m]);
                while (queue.Count > 0)
                {
                    if (!map.TryGetValue(queue.Dequeue(), out var next)) continue;
                    foreach (var type in next)
                    {
                        if (--steps < 0 || links.Count >= MaxLinks) throw new InspectionLimitException("スクリプトとの照合量");
                        if (!seen.Add(type)) continue;
                        queue.Enqueue(type);
                        if (methods.ContainsKey((type, methodNames[m])) == declared || declared && methods.ContainsKey((type, methodNames[m].Substring(methodNames[m].LastIndexOf('.') + 1))))
                        {
                            // 同じ名前のオーバーロードは1つにまとめる
                            if (named.TryGetValue((type, links[index].name), out var link)) { link.to.Add(index); continue; }
                            link = new CodeLink { type = types[type].name, name = links[index].name, to = { index } };
                            named.Add((type, link.name), link);
                            links.Add(link);
                        }
                    }
                }
            }
            // 型の多いDLLで別名をすべて作ると上限を超えるので、ほかのファイルを呼ぶだけのメソッドの分は省く
            for (var i = 0; i < (order.Count <= 20000 ? order.Count : reaching); i++)
            {
                if (methodNames[order[i]][0] == '.' || methodNames[order[i]][0] == '<') continue;
                Related(order[i], i, children, false);
                Related(order[i], i, parents, true);
            }
            report.links = links;
        }

        // スクリプトからは、プロパティやイベント、明示的な実装を元の名前で呼ぶ
        static readonly string[] Accessors = { "get_", "set_", "add_", "remove_" };

        static string ShortName(string name)
        {
            if (name.Length == 0 || name[0] == '.' || name[0] == '<') return name;
            name = name.Substring(name.LastIndexOf('.') + 1);
            foreach (var prefix in Accessors)
                if (name.StartsWith(prefix, StringComparison.Ordinal)) return name.Substring(prefix.Length);
            return name;
        }

        static void Append<T>(Dictionary<T, List<int>> map, T key, int value)
        {
            if (!map.TryGetValue(key, out var list)) map[key] = list = new List<int>();
            list.Add(value);
        }

        void ReadAttributes(CodeType[] types, CodeMember[] members, int[] typeOf)
        {
            for (var i = 1; i <= rows[12]; i++)
            {
                var (table, row) = CodedCell(12, i, 0, "HCA");
                if (table != TypeDef && table != MethodDef) continue;
                var (ctorTable, ctor) = CodedCell(12, i, 1, "CAT");
                // ModuleInitializerのように、属性の型を自分のDLLの中で定義していることもある
                string name;
                if (ctorTable == MethodDef) name = types[typeOf[ctor]].name;
                else if (ctorTable == MemberRef)
                {
                    var (parentTable, parent) = CodedCell(MemberRef, ctor, 0, "MRP");
                    name = TypeName(parentTable, parent).Name;
                }
                else continue;
                if (name.EndsWith("Attribute", StringComparison.Ordinal)) name = name.Substring(0, name.Length - 9);
                (table == TypeDef ? types[row].attributes : members[row].attributes).Add(name);
            }
        }

        IEnumerable<int> LocalMethods(int table, int row)
        {
            if (table == MethodDef) { yield return row; yield break; }
            var (pt, p) = CodedCell(MemberRef, row, 0, "MRP");
            var owner = TypeName(pt, p).Def;
            if (owner != 0 && methods.TryGetValue((owner, Text(MemberRef, row, 1)), out var candidates))
                foreach (var m in candidates)
                    if (SameSignature(Cell(MethodDef, m, 4), Cell(MemberRef, row, 2))) yield return m;
        }

        List<int> VirtualTargets(int declaration)
        {
            if (dispatch.TryGetValue(declaration, out var cached)) return cached;
            var owner = typeOf[declaration];
            var name = Text(MethodDef, declaration, 3);
            var contract = (Cell(TypeDef, owner, 0) & (int)TypeAttributes.Interface) != 0;
            if (!children.ContainsKey(owner) && !implementations.ContainsKey(declaration))
                return dispatch[declaration] = new List<int>();
            var targets = new HashSet<int>();
            var explicitTypes = new HashSet<int>();
            if (implementations.TryGetValue(declaration, out var mapped))
                foreach (var m in mapped) { targets.Add(m); explicitTypes.Add(typeOf[m]); }

            var seen = new HashSet<int> { owner };
            var queue = new Queue<int>();
            queue.Enqueue(owner);
            while (queue.Count > 0)
            {
                var parent = queue.Dequeue();
                if (!children.TryGetValue(parent, out var next)) continue;
                foreach (var type in next)
                {
                    Spend();
                    if (!seen.Add(type)) continue;
                    var hidden = false;
                    // 実装型自身に宣言がなくても、基底クラスの公開メソッドが実装になる。
                    if (contract && (Cell(TypeDef, parent, 0) & (int)TypeAttributes.Interface) != 0)
                    {
                        var current = type;
                        for (var depth = 0; current != 0 && !explicitTypes.Contains(current); depth++, current = parentType[current])
                        {
                            Spend();
                            if (depth >= 256) throw new InspectionLimitException("DLLの継承の深さ");
                            if (!methods.TryGetValue((current, name), out var inherited)) continue;
                            var matched = false;
                            foreach (var m in inherited)
                            {
                                Spend();
                                var flags = (MethodAttributes)Cell(MethodDef, m, 2);
                                if ((flags & (MethodAttributes.MemberAccessMask | MethodAttributes.Static)) != MethodAttributes.Public || !Matches(declaration, m)) continue;
                                targets.Add(m);
                                matched = true;
                            }
                            if (matched) break;
                        }
                        queue.Enqueue(type);
                        continue;
                    }
                    if (!explicitTypes.Contains(type) && methods.TryGetValue((type, name), out var list))
                    {
                        foreach (var m in list)
                        {
                            Spend();
                            var flags = (MethodAttributes)Cell(MethodDef, m, 2);
                            if ((flags & MethodAttributes.Virtual) == 0 || !Matches(declaration, m)) continue;
                            if ((flags & MethodAttributes.NewSlot) != 0) hidden = true;
                            else targets.Add(m);
                        }
                    }
                    if (!hidden) queue.Enqueue(type);
                }
            }
            return dispatch[declaration] = targets.ToList();
        }

        bool SameSignature(int left, int right)
        {
            Spend();
            if (left == right) return true;
            var (a, length) = Blob("#Blob", left);
            var (other, size) = Blob("#Blob", right);
            if (length != size) return false;
            Spend(length);
            for (var i = 0; i < length; i++) if (b[a + i] != b[other + i]) return false;
            return true;
        }

        bool Matches(int declaration, int method)
        {
            var left = Cell(MethodDef, declaration, 4);
            var right = Cell(MethodDef, method, 4);
            if (SameSignature(left, right)) return true;
            if (!Text(TypeDef, typeOf[declaration], 1).Contains("`")) return false;
            var (a, length) = Blob("#Blob", left);
            var (bPos, _) = Blob("#Blob", right);
            // 型引数の具体化でシグネチャが変わる場合は、引数の個数までで候補を残す。
            Spend(length);
            if (Array.IndexOf(b, (byte)0x13, a, length) < 0 || b[a] != b[bPos]) return false;
            var generic = (b[a] & 0x10) != 0;
            a++; bPos++;
            if (generic && Compressed(ref a) != Compressed(ref bPos)) return false;
            return Compressed(ref a) == Compressed(ref bPos);
        }

        // 1回のReadManagedの逐次ループだけで共有する。参照先も文字列も結果にはコピーし、
        // 例外で中断した場合も次の本体の先頭で必ず空にする。
        sealed class MethodScratch
        {
            public HashSet<int> Calls = new HashSet<int>();
            public HashSet<string> Outside = new HashSet<string>();
            public List<string> Literals = new List<string>();

            public void Reset()
            {
                if (Calls.Count > 256) Calls = new HashSet<int>();
                else Calls.Clear();
                if (Outside.Count > 256) Outside = new HashSet<string>();
                else Outside.Clear();
                if (Literals.Count > 256) Literals = new List<string>();
                else Literals.Clear();
            }
        }

        void ReadBody(int at, CodeMember member, List<int> calls, CodeType[] types, MethodScratch scratch)
        {
            scratch.Reset();
            var seenCalls = scratch.Calls;
            var outsideCalls = scratch.Outside;
            var literals = scratch.Literals;
            int size;
            if ((b[at] & 3) == 2) size = b[at++] >> 2;
            else { size = I32(at + 4); at += (b[at + 1] >> 4) * 4; }
            var end = checked(at + size);
            if (end > b.Length) throw new InvalidDataException();

            var number = -1; // 直前に積んだ小さい整数
            int numberCount = 0, secondNumber = 0; // 呼び出しごとに個数とFileAccessに当たる2つ目だけを使う
            var constant = false; // 直前の呼び出しのあとに、文字列をそのまま積んだか
            var lastStringEnd = -1;
            var literalNames = false;
            var typeLiteral = false;
            (string Ns, string Name, int Def) argument = default; // 直前の型引数かtypeofの型
            (string Ns, string Name, int Def) xmlTarget = default;
            Dictionary<int, (string Ns, string Name, int Def)> xmlLocals = null;
            var xmlStoreAt = -1;
            void Call(int method)
            {
                Spend();
                if (method <= 0 || method >= typeOf.Length) throw new InvalidDataException();
                if (seenCalls.Add(method)) calls.Add(method);
            }
            void Target(int table, int row, bool dispatchVirtual)
            {
                if (table == MethodSpec)
                {
                    argument = Instantiated(Cell(MethodSpec, row, 1));
                    (table, row) = CodedCell(MethodSpec, row, 0, "MDR");
                }
                if (table == MethodDef)
                {
                    Call(row);
                    if (dispatchVirtual && (Cell(MethodDef, row, 2) & 0x40) != 0)
                        foreach (var m in VirtualTargets(row)) Call(m);
                    var owner = typeOf[row];
                    Initialize(owner);
                    if (methodNames[row] == ".ctor")
                        foreach (var m in implied[owner] ??= ImpliedMethods(owner)) Call(m);
                    return;
                }
                if (table == Field)
                {
                    if (row <= 0 || row >= fieldOwner.Length) throw new InvalidDataException();
                    if (fieldOwner[row] == 0) fieldOwner[row] = Owner(row, 4);
                    Initialize(fieldOwner[row]);
                    return;
                }
                if (table != MemberRef) return;
                if (row > 0 && row < quietRefs.Length)
                {
                    var name = outsideRefs[row] ??= OutsideName(row);
                    if (name.Length > 0) outsideCalls.Add(name);
                    if (quietRefs[row]) return;
                }
                var (parentTable, parent) = CodedCell(MemberRef, row, 0, "MRP");
                var (ns, type, def) = TypeName(parentTable, parent);
                var memberName = Text(MemberRef, row, 1);
                if (def != 0)
                {
                    foreach (var m in localRefs[row] ??= LocalMethods(table, row).ToArray()) Target(MethodDef, m, dispatchVirtual);
                    Initialize(def);
                    return;
                }
                if (!External(ns, type, memberName, row)) quietRefs[row] = true;
            }
            void Initialize(int type)
            {
                // 型に触れると静的コンストラクタも動く。
                // イテレータや非同期メソッドの本体は、コンパイラが作る「<元の名前>d__番号」の型に入っている。触れた時点で中まで動くとみなす
                foreach (var m in initializers[type] ??= Named(type, ".cctor").Concat(types[type].name.Contains(">d__") ? Named(type, "MoveNext") : Enumerable.Empty<int>()).ToArray()) Call(m);
            }
            int Owner(int row, int column)
            {
                // 型の表は、フィールドやメソッドの開始番号の順に並んでいる
                int low = 1, high = rows[TypeDef];
                while (low < high)
                {
                    var middle = (low + high + 1) / 2;
                    if (Cell(TypeDef, middle, column) <= row) low = middle; else high = middle - 1;
                }
                return low;
            }
            // 呼び出し方にかかわらず知らせるものがなければfalse
            bool External(string ns, string type, string name, int row)
            {
                if (ns == "System.Diagnostics" && type == "ProcessStartInfo" && name.StartsWith("get_", StringComparison.Ordinal)) return false;
                if (name.StartsWith("get_", StringComparison.Ordinal) || name.StartsWith("set_", StringComparison.Ordinal)) name = name.Substring(4);
                var message = ns == "UnityEngine" && CodeRules.IsMessage(name);
                var named = constant && CodeRules.Invokers.Contains(name);
                // 引数が複数あると、最後に積んだ文字列は送信するデータかもしれない。
                if (message && named && lastStringEnd == at - 1 && ParameterCount(row, out _, out _) != 1) named = false;
                if (named)
                {
                    var text = CodeRules.NameIn(literals[literals.Count - 1]);
                    if (text.Length > 0 && text.Length <= 512) outsideCalls.Add("\"" + text);
                    foreach (var m in ByText(text)) Call(m);
                }
                var unity = ns == "UnityEngine" || ns.StartsWith("UnityEditor", StringComparison.Ordinal);
                var loader = unity && CallGraph.IsLoader(type, name);
                var maker = unity && CallGraph.Makers.Contains(name);
                var typed = CodeRules.TypedCalls.TryGetValue(name, out var call) && CodeRules.MatchesOwner(ns + "." + type, call.Owner);
                if (type == "XmlSerializer" && ns + "." + type == CodeRules.XmlSerializer)
                {
                    // 同じメソッドで作ったシリアライザーが読み込む型。作っただけでは初期化しない。
                    if (name == ".ctor")
                    {
                        // 最適化で別のシリアライザーが評価スタックに残る。直後にpopする結果で上書きしない。
                        if (at + 4 < end && b[at + 4] == 0x26) return true;
                        xmlTarget = argument;
                        xmlStoreAt = at + 4;
                        return true;
                    }
                    if (name == "Deserialize")
                    {
                        typed = true;
                        argument = xmlTarget;
                        xmlTarget = default;
                        call.Use = CodeRules.TypeUse.Construct;
                    }
                }
                if (typed && !string.IsNullOrEmpty(argument.Name))
                {
                    if (argument.Def != 0)
                    {
                        Initialize(argument.Def);
                        if (call.Use == CodeRules.TypeUse.Construct)
                            foreach (var m in Named(argument.Def, ".ctor")) Call(m);
                        if (call.Use == CodeRules.TypeUse.Load)
                            foreach (var entry in CallGraph.LoadedCalls)
                                foreach (var m in Named(argument.Def, entry)) Call(m);
                    }
                    else if (call.Use == CodeRules.TypeUse.Load) outsideCalls.Add("@" + FullName(argument));
                    else outsideCalls.Add(FullName(argument) + (call.Use == CodeRules.TypeUse.Initialize ? ":.cctor" : ":.ctor"));
                }
                // 型名の読み取りと上限の消費は命令の位置で行い、外部参照に残るときだけ連結する。
                if (loader || maker && !string.IsNullOrEmpty(argument.Name))
                    outsideCalls.Add(string.IsNullOrEmpty(argument.Name) ? "@" : "@" + FullName(argument));
                var certificate = name == "ServerCertificateValidationCallback" || name == "ServerCertificateCustomValidationCallback";
                if (certificate)
                    member.hits.Add(new CodeHit { kind = CodeKind.Network, what = "通信相手の証明書の確認を変える", strong = true });
                var reflection = ns == "System" && type == "Type" && (name == "GetMethod" || name == "InvokeMember" || name == "GetType" && FirstParameter(row) == 0x0E);
                if (reflection && !constant || message && (!named || lastStringEnd != at - 1))
                    member.hits.Add(new CodeHit { kind = CodeKind.Reflection, what = name, reviewOnAdd = true });
                var api = CodeRules.Find(ns, type, name);
                if (api == null) return certificate || reflection || loader || maker || typed || CodeRules.Invokers.Contains(name);
                if (type == "Activator" && name == "CreateInstance")
                {
                    // CreateInstance<T>()、typeof(T)、直接書いた型名は呼び出し先が決まっている。
                    var parameter = FirstParameter(row);
                    if (parameter == 0 || parameter == 0x12 && typeLiteral || parameter == 0x0E && literalNames) return true;
                }
                // 引数は開き方、読み書きの区別の順。区別が1なら読むだけ
                if ((type == "FileStream" || type == "File" && name == "Open") && numberCount > 1 && secondNumber == 1) return true;
                // SpecialFolderの名前はコンパイルすると番号になる（7と24がスタートアップ）
                if (name == "GetFolderPath" && (number == 7 || number == 24)) member.hits.Add(new CodeHit { kind = CodeKind.Startup, what = "スタートアップのフォルダ", strong = true });
                var strong = api.AlwaysReview(name);
                if (api.Kind == CodeKind.DynamicCode && name == "Load")
                {
                    var parameter = FirstParameter(row);
                    if (parameter == 0x0E && constant) return true;
                    strong = parameter == 0x1D; // バイト列から読み込む
                }
                member.hits.Add(new CodeHit { kind = api.Kind, what = name == ".ctor" ? type : $"{type}.{name}", strong = strong,
                    reviewOnAdd = api.Kind == CodeKind.Reflection && type == "Binder" });
                return true;
            }

            while (at < end)
            {
                Spend();
                if (member.hits.Count > 50000 || numberCount > 500000) throw new InspectionLimitException("メソッド内の解析量");
                if (xmlStoreAt == at || xmlLocals != null)
                {
                    // コンストラクタ直後にローカルへ退避した場合は、その変数から読んだときだけ結び付ける。
                    var opcode = b[at] == 0xFE ? 0xFE00 | b[at + 1] : b[at];
                    int slot = opcode switch
                    {
                        >= 0x06 and <= 0x0D => (opcode - 0x06) % 4, // ldloc.0～3 / stloc.0～3
                        0x11 or 0x13 => b[at + 1],
                        0xFE0C or 0xFE0E => U16(at + 2),
                        _ => -1
                    };
                    if (slot >= 0 && opcode is >= 0x0A and <= 0x0D or 0x13 or 0xFE0E)
                    {
                        if (at == xmlStoreAt)
                        {
                            xmlLocals ??= new Dictionary<int, (string, string, int)>();
                            xmlLocals[slot] = xmlTarget;
                            xmlTarget = default;
                        }
                        else xmlLocals?.Remove(slot);
                    }
                    else if (slot >= 0 && xmlLocals != null && xmlLocals.TryGetValue(slot, out var saved)) xmlTarget = saved;
                }
                var dispatchVirtual = b[at] == 0x6F || (b[at] == 0xFE && b[at + 1] == 0x07); // callvirt / ldvirtftn
                var op = b[at] == 0xFE ? TwoByte[b[++at]] : OneByte[b[at]];
                if (b[at] >= 0x16 && b[at] <= 0x1F)
                {
                    number = b[at] == 0x1F ? b[at + 1] : b[at] - 0x16;
                    if (++numberCount == 2) secondNumber = number;
                }
                at++;
                switch (op)
                {
                    case null: throw new InvalidDataException();
                    case OperandType.InlineNone: break;
                    case OperandType.ShortInlineBrTarget:
                    case OperandType.ShortInlineI:
                    case OperandType.ShortInlineVar: at++; break;
                    case OperandType.InlineVar: at += 2; break;
                    case OperandType.InlineI8:
                    case OperandType.InlineR: at += 8; break;
                    case OperandType.InlineSwitch: at = checked(at + 4 + I32(at) * 4); break;
                    case OperandType.InlineString:
                        // CreateInstance(assemblyName, typeName)は片方だけ文字列でも呼べる。
                        literalNames = lastStringEnd == at - 1;
                        lastStringEnd = at + 4;
                        var offset = I32(at) & 0xFFFFFF;
                        var (start, length) = Blob("#US", offset);
                        if (length > 1)
                        {
                            if (userStrings > 0 && textBytes >= length)
                            {
                                userStrings--;
                                textBytes -= length;
                                if (!textsByOffset.TryGetValue(offset, out var text))
                                {
                                    text = Encoding.Unicode.GetString(b, start, length - 1);
                                    if (textsByOffset.Count < 65536 && length <= 4096) textsByOffset.Add(offset, text);
                                }
                                literals.Add(text);
                                if (!quietTexts.Contains(offset))
                                {
                                    var before = member.hits.Count;
                                    report.Collect(member.hits, CodeRules.TextHits(text, 0));
                                    if (member.hits.Count == before && !report.timedOut) quietTexts.Add(offset);
                                }
                            }
                            else report.Stop(new InspectionLimitException("DLLの文字列の総量").Message);
                        }
                        constant = length > 1 && literals.Count > 0;
                        at += 4;
                        break;
                    case OperandType.InlineMethod:
                    case OperandType.InlineField:
                    case OperandType.InlineTok:
                    case OperandType.InlineType:
                        var token = U32(at);
                        var table = (int)(token >> 24);
                        var row = (int)(token & 0xFFFFFF);
                        Target(table, row, dispatchVirtual);
                        if (op == OperandType.InlineTok && (table <= TypeDef || table == TypeSpec)) argument = TypeName(table, row);
                        if (op == OperandType.InlineMethod)
                        {
                            constant = false;
                            literalNames = false;
                            numberCount = 0;
                            // typeof(T).TypeHandleでは次の呼び出しまで元の型を保持する。
                            var method = table == MemberRef ? Text(MemberRef, row, 1) : null;
                            var typeHandle = typeLiteral && method == "get_TypeHandle";
                            typeLiteral = method == "GetTypeFromHandle";
                            if (!typeLiteral && !typeHandle) argument = default;
                        }
                        at += 4;
                        break;
                    default: at += 4; break;
                }
            }
            if (at != end) throw new InvalidDataException();
            member.hits = CodeRules.Finish(member.hits, literals, report);
            member.refs.AddRange(outsideCalls);
        }

        static string FullName((string Ns, string Name, int Def) type) => type.Ns.Length == 0 ? type.Name : type.Ns + "." + type.Name;

        /// <summary>型引数が1つのジェネリックメソッドの、その型の名前。分からなければnull</summary>
        (string Ns, string Name, int Def) Instantiated(int blob)
        {
            var (at, length) = Blob("#Blob", blob);
            if (length < 4 || b[at] != 0x0A || b[at + 1] != 1) return default;
            return TypeDefinition(at + 2, at + length);
        }

        // 標準のDLLへの呼び出しは数が多く、保留したファイルにはつながらないので記録しない
        static readonly HashSet<string> Standard = new HashSet<string> { "mscorlib", "netstandard", "System", "UnityEngine", "UnityEditor", "Microsoft.CSharp" };
        static bool IsStandard(string assembly) => Standard.Contains(assembly) || assembly.StartsWith("System.", StringComparison.Ordinal) ||
            (assembly.StartsWith("UnityEngine.", StringComparison.Ordinal) || assembly.StartsWith("UnityEditor.", StringComparison.Ordinal)) && assembly.EndsWith("Module", StringComparison.Ordinal);

        /// <summary>保留したほかのファイルかもしれない呼び出し先なら、その名前。標準のDLLか、このDLLの中なら空</summary>
        string OutsideName(int memberRef)
        {
            var (table, row) = CodedCell(MemberRef, memberRef, 0, "MRP");
            if (table == TypeSpec)
            {
                var (at, length) = Blob("#Blob", Cell(TypeSpec, row, 0));
                if (length < 3 || b[at] != 0x15) return "";
                at += 2;
                var value = Compressed(ref at);
                (table, row) = ((value & 3) < 2 ? Coded["TDR"].Tables[value & 3] : 0, value >> 2);
            }
            if (table != TypeRef || row == 0) return "";
            var type = TypeName(TypeRef, row);
            var (scope, owner) = CodedCell(TypeRef, row, 0, "RS");
            for (var depth = 0; scope == TypeRef && depth < 256; depth++) (scope, owner) = CodedCell(TypeRef, owner, 0, "RS");
            return scope != AssemblyRef || owner == 0 || IsStandard(Text(AssemblyRef, owner, 6)) ? "" : FullName(type) + ":" + ShortName(Text(MemberRef, memberRef, 1));
        }

        static readonly string[] ImpliedNames = CallGraph.Implicit.Concat(new[] { "System.IDisposable.Dispose", "System.Collections.IEnumerable.GetEnumerator" }).ToArray();

        Dictionary<string, List<int>> methodsByName, typesByName;

        /// <summary>GetMethod("Run")やGetType("Tool")のように、文字列で渡された名前が指すこのDLLのメソッド</summary>
        IEnumerable<int> ByText(string text)
        {
            if (methodsByName == null)
            {
                methodsByName = new Dictionary<string, List<int>>();
                typesByName = new Dictionary<string, List<int>>();
                for (var i = 1; i < methodNames.Length; i++) Append(methodsByName, methodNames[i], i);
                for (var i = 1; i <= rows[TypeDef]; i++) Append(typesByName, Text(TypeDef, i, 1), i);
            }
            text = CodeRules.NameIn(text);
            if (methodsByName.TryGetValue(text, out var found) && found.Select(m => typeOf[m]).Distinct().Take(6).Count() <= 5)
                foreach (var m in found) yield return m;
            if (typesByName.TryGetValue(text.Substring(text.LastIndexOf('.') + 1), out var named) && named.Count <= 5)
                foreach (var type in named)
                foreach (var m in Named(type, ".cctor").Concat(Named(type, ".ctor"))) yield return m;
        }

        int[] ImpliedMethods(int owner)
        {
            List<int> result = null;
            foreach (var name in ImpliedNames)
                if (methods.TryGetValue((owner, name), out var list))
                    (result ??= new List<int>()).AddRange(list);
            return result?.ToArray() ?? Array.Empty<int>();
        }

        IEnumerable<int> Named(int type, string name) => methods.TryGetValue((type, name), out var list) ? list : Enumerable.Empty<int>();

        int ParameterCount(int memberRef, out int at, out int end)
        {
            var signature = Blob("#Blob", Cell(MemberRef, memberRef, 2));
            at = signature.Start;
            end = at + signature.Length;
            if ((b[at++] & 0x10) != 0) Compressed(ref at);
            return Compressed(ref at);
        }

        int FirstParameter(int memberRef)
        {
            if (ParameterCount(memberRef, out var at, out var end) == 0) return 0;
            // 戻り値の型を読み飛ばす。ここで見るメソッドの戻り値は、クラスか組み込みの型
            var type = b[at++];
            if (type == 0x12 || type == 0x11) Compressed(ref at);
            return at < end ? b[at] : 0;
        }

        // 埋め込まれた実行ファイルを探す。配列の初期値とリソースの2通りがある
        void ReadData(int cli)
        {
            for (var i = 1; i <= rows[29]; i++)
            {
                int at;
                try { at = FileOffset((uint)Cell(29, i, 0)); }
                catch (InvalidDataException) { continue; }
                if (IsEmbeddedPe(at)) report.Add(new CodeHit { kind = CodeKind.Hidden, what = "配列の中の実行ファイル", strong = true });
            }
            var resources = U32(cli + 24);
            if (resources == 0) return;
            for (var i = 1; i <= rows[40]; i++)
            {
                if (Cell(40, i, 3) != 0) continue;
                var name = Text(40, i, 2);
                if (IsEmbeddedPe(checked(FileOffset(resources) + Cell(40, i, 0) + 4))) report.Add(new CodeHit { kind = CodeKind.Hidden, what = $"埋め込まれた実行ファイル（{name}）", strong = true });
                else if (name.StartsWith("costura.", StringComparison.OrdinalIgnoreCase)) report.Add(new CodeHit { kind = CodeKind.Hidden, what = $"圧縮して埋め込まれたDLL（{name}）" });
            }
        }

        bool IsEmbeddedPe(int at)
        {
            if (at < 0 || at >= b.Length - 64 || b[at] != 'M' || b[at + 1] != 'Z') return false;
            var header = BitConverter.ToInt32(b, at + 60);
            return header > 0 && header < b.Length - at - 4 && b[at + header] == 'P' && b[at + header + 1] == 'E';
        }
    }
}
