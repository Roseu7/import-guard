using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using Roseu7.ImportGuard;

// 使い方: dotnet run --project tests            … 下の例をすべて確かめる
//         dotnet run --project tests -- <場所>  … そのフォルダのスクリプトとDLLを調べて結果を出す（誤検知と速さの確認用）
static class Program
{
    static int failed, count;

    static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length == 1 && args[0] == "--dll")
        {
            Dll();
            Console.WriteLine($"{count - failed}/{count}件成功");
            return failed == 0 ? 0 : 1;
        }
        if (args.Length > 0)
        {
            foreach (var path in args) Show(path);
            return 0;
        }
        PackagePaths();
        Scripts();
        ClientAndReflectionCalls();
        TypedCalls();
        Ordinary();
        Dll();
        Others();
        Routes();
        Callbacks();
        BetweenDlls();
        Lines();
        Limits();
        Console.WriteLine($"{count - failed}/{count}件成功");
        return failed == 0 ? 0 : 1;
    }

    static List<CodeFinding> Run(params string[] sources) =>
        CodeInspector.Combine(sources.Select((s, i) => ($"{i}.cs", CodeInspector.InspectFile($"Assets/{i}.cs", Encoding.UTF8.GetBytes(s), null))));

    static void Check(string name, bool ok, List<CodeFinding> found)
    {
        count++;
        if (ok) return;
        failed++;
        Console.WriteLine($"失敗: {name}");
        foreach (var f in found) Console.WriteLine($"    {(f.Attention ? "!" : " ")}{f.Hit.kind} {f.Hit.what} {f.Trigger} {f.Route ?? f.Where}");
    }

    static void Finds(string name, CodeKind kind, CodeTrigger trigger, params string[] sources)
    {
        var found = Run(sources);
        Check(name, found.Any(f => f.Hit.kind == kind && f.Trigger == trigger), found);
    }

    static void Strong(string name, CodeKind kind, params string[] sources)
    {
        var found = Run(sources);
        Check(name, found.Any(f => f.Hit.kind == kind && f.Hit.strong), found);
    }

    static void Quiet(string name, params string[] sources)
    {
        var found = Run(sources);
        Check(name, !found.Any(f => f.Attention), found);
    }

    static string OnLoad(string body, string usings = "using System.Diagnostics;") =>
        $"using UnityEditor; {usings} [InitializeOnLoad] static class A {{ static A() {{ {body} }} }}";

    static void PackagePaths()
    {
        var root = Path.GetFullPath("Project");
        var none = new List<CodeFinding>();
        foreach (var path in new[] { "Assets/素材 01/色.mat", "Assets/Editor/Example.cs", "Packages/manifest.json" })
            Check("通常の相対パスを維持する " + path, PackagePath.Normalize(root, path) == path, none);
        foreach (var path in new[] { "", "../Outside.txt", "Assets/Note.meta. ", Path.Combine(root, "Note.txt"),
                     "Assets/Name:Part.txt", "Assets/Art:01/Note.txt", "\tAssets/Note.txt", "Assets/Note.txt\u0000", "Assets/Note.txt\t" })
            Check("不正な書き込み先を除外する " + System.Text.Json.JsonSerializer.Serialize(path), PackagePath.Normalize(root, path) == null, none);
    }

    static void TypedCalls()
    {
        const string models = @"using System;
            namespace Colors { class Palette<T> { static Palette() { _ = new System.Net.Http.HttpClient(); } } }
            namespace Other { class Palette<T> { static Palette() { _ = Environment.UserName; } } }
            class Shade { static Shade() { _ = Environment.UserName; } }";
        const string imports = "using UnityEngine; using System.Runtime.CompilerServices; using System.Xml.Serialization; using C = Colors; using static Newtonsoft.Json.JsonConvert;";
        foreach (var body in new[] {
            "JsonUtility.FromJson<Colors.Palette<int>>(text);",
            "RuntimeHelpers.RunClassConstructor(typeof(Colors.Palette<int>).TypeHandle);",
            "JsonUtility.FromJson(text, typeof(global::Colors.Palette<Shade>));",
            "DeserializeObject<C.Palette<Shade>>(text);",
            "Newtonsoft.Json.JsonConvert.DeserializeObject<Colors.Palette<System.Collections.Generic.List<Shade>>>(text);",
            "System.Text.Json.JsonSerializer.Deserialize<Colors.Palette<Shade>>(text);",
            "new System.Xml.Serialization.XmlSerializer(typeof(Colors.Palette<Shade>)).Deserialize(reader);",
            "var xml = new XmlSerializer(typeof(Colors.Palette<int>)); xml.Deserialize(reader);",
            "UnityEngine.AddressableAssets.Addressables.LoadAssetAsync<Colors.Palette<int>>(key);",
            "UnityEngine.Addressables.Addressables.LoadAssetAsync<Colors.Palette<int>>(key);"
        })
        {
            var found = Run(OnLoad(body, imports), models);
            Check("生成する型だけを初期化 " + body,
                found.Any(f => f.Hit.kind == CodeKind.Network && f.Trigger == CodeTrigger.OnAdd && f.Attention)
                && !found.Any(f => f.Hit.what == "Environment.UserName" && f.Trigger == CodeTrigger.OnAdd), found);
        }
        const string plain = @"using System;
            namespace Colors { class Palette { static Palette() { _ = Environment.MachineName; } } }
            namespace Other { class Palette { static Palette() { _ = Environment.UserName; } } }";
        foreach (var body in new[] { "JsonUtility.FromJson<Colors.Palette>(text);",
            "RuntimeHelpers.RunClassConstructor(typeof(Colors.Palette).TypeHandle);" })
        {
            var found = Run(OnLoad(body, imports), plain);
            Check("同名の型は名前空間で区別 " + body,
                found.Any(f => f.Hit.what == "Environment.MachineName" && f.Trigger == CodeTrigger.OnAdd)
                && !found.Any(f => f.Hit.what == "Environment.UserName" && f.Trigger == CodeTrigger.OnAdd), found);
        }
        var unused = Run(OnLoad(@"_ = typeof(Colors.Palette<int>); _ = new XmlSerializer(typeof(Colors.Palette<int>));
            Other.JsonSerializer.Deserialize<Colors.Palette<int>>(text); Inspect<Colors.Palette<int>>();", imports), models);
        Check("型の参照、XMLの準備、別のAPIでは初期化しない",
            !unused.Any(f => f.Trigger == CodeTrigger.OnAdd && (f.Attention || f.Hit.kind == CodeKind.Identity)), unused);
    }

    static void ClientAndReflectionCalls()
    {
        const string imports = "using System; using System.Net; using System.Reflection; using System.Linq;";
        var source = Run(OnLoad("var c = (WebClient)Activator.CreateInstance(typeof(WebClient)); c.DownloadString(uri);", imports));
        Check("型から生成した値でも通信メソッドを表示する", source.Any(f => f.Hit.what == "WebClient.DownloadString" && f.Attention)
            && !source.Any(f => f.Hit.kind == CodeKind.Reflection), source);
        foreach (var (type, call) in new[] {
            ("System.Net.WebClient", "UploadData(uri, data)"), ("System.Net.Http.HttpClient", "GetAsync(uri)"),
            ("System.Net.Sockets.Socket", "Send(data)"), ("System.Net.Sockets.TcpClient", "ConnectAsync(host, port)"),
            ("System.Net.Sockets.UdpClient", "ReceiveAsync()"), ("System.Net.WebSockets.ClientWebSocket", "SendAsync(data, kind, true, token)"),
            ("System.Net.Mail.SmtpClient", "SendMailAsync(message)") })
            Finds(type + "を引数で受け取る", CodeKind.Network, CodeTrigger.Unknown, $"class A {{ void F({type} c) {{ c.{call}; }} }}");
        var settings = Run("using System.Diagnostics; class A { void Set(ProcessStartInfo p) { p.FileName = path; } string Read(ProcessStartInfo p) => p.FileName; }");
        Check("受け取った起動設定は書き込みだけを表示する", settings.Count == 1 && settings[0].Hit.what == "ProcessStartInfo.FileName" && settings[0].Where == "A.Set", settings);
        foreach (var body in new[] { "var m = typeof(A).GetMethods()[0]; m.Invoke(null, null);",
                     "var list = typeof(A).GetMethods(); foreach (var m in list) m.Invoke(null, null);",
                     "typeof(A).GetMembers().OfType<MethodInfo>().First().Invoke(null, null);",
                     "typeof(A).GetConstructors()[0].Invoke(null);", "Type.GetType(typeName).GetMethod(methodName);",
                     "Type.GetType(\"Panel.\" + key);", "typeof(A).GetMethod(name).Invoke(null, null);",
                     "dynamic d = Get(); d.Run();", "dynamic d = Get(); d();", "((dynamic)obj).Run();" })
        {
            var found = Run(OnLoad(body, imports));
            Check("追加時に呼び出し先が決まる処理を強調する " + body,
                found.Any(f => f.Hit.kind == CodeKind.Reflection && f.Trigger == CodeTrigger.OnAdd && f.Attention), found);
        }
        foreach (var body in new[] { "MethodBase m = Find(); m.Invoke(null, null);", "Activator.CreateInstance(t);", "Activator.CreateInstance(\"Example\", name);" })
        {
            var found = Run(OnLoad(body, imports));
            Check("型やメソッドの参照だけなら通常表示 " + body,
                found.Any(f => f.Hit.kind == CodeKind.Reflection && f.Trigger == CodeTrigger.OnAdd) && !found.Any(f => f.Attention), found);
        }
        var ordinary = Run(OnLoad("var names = typeof(A).GetMembers(); Action action = Get(); action.Invoke(); dynamic unused = null; Activator.CreateInstance<object>(); var a = typeof(A).GetMethod(\"Go\").CreateDelegate<Action>(); a.Invoke();", imports));
        Check("一覧取得、通常のデリゲート、型指定の生成だけでは動的呼び出しにしない", !ordinary.Any(f => f.Hit.kind == CodeKind.Reflection || f.Attention), ordinary);
        Quiet("メニューからの動的な呼び出しは通常表示", "class Tool { [MenuItem(\"Test\")] static void Open() { dynamic item = Get(); item.Show(); } }");

        const string model = "using System; class Model { static Model() { var label = Environment.MachineName; } public Model() { var value = Environment.UserName; } }";
        foreach (var body in new[] { "JsonUtility.FromJson<Model>(text);", "JsonUtility.FromJson(text, typeof(Model));",
                     "RuntimeHelpers.RunClassConstructor(typeof(Model).TypeHandle);" })
        {
            var found = Run(OnLoad(body, "using UnityEngine; using System.Runtime.CompilerServices;"), model);
            Check("型初期化とインスタンス生成の区別 " + body,
                found.Any(f => f.Hit.what == "Environment.MachineName" && f.Trigger == CodeTrigger.OnAdd)
                && !found.Any(f => f.Hit.what == "Environment.UserName" && f.Trigger == CodeTrigger.OnAdd), found);
        }
        var messages = Run(OnLoad("var message = nameof(Refresh); target.SendMessage(message);"),
            "using System; class Panel { void Refresh() { var label = Environment.MachineName; } }");
        Check("変数からメッセージの候補を追う", messages.Any(f => f.Hit.kind == CodeKind.Identity && f.Trigger == CodeTrigger.OnAdd), messages);
        var unknown = Run(OnLoad("target.SendMessage(GetName(), \"Refresh\");"), "using System; class Panel { void Refresh() { var label = Environment.MachineName; } }");
        Check("送信先不明のメッセージを強調し、第2引数を宛先にしない",
            unknown.Any(f => f.Hit.what == "SendMessage" && f.Attention)
            && !unknown.Any(f => f.Hit.kind == CodeKind.Identity && f.Trigger == CodeTrigger.OnAdd), unknown);
        Quiet("固定メッセージは通常表示", OnLoad("target.SendMessage(nameof(Refresh));"));
        Quiet("メニュー操作時のメッセージは通常表示", "class A { [MenuItem(\"Test\")] static void Open() { target.SendMessage(methodName); } }");
        foreach (var name in new[] { "LoadLibrary", "LoadLibraryW", "LoadLibraryExA", "GetProcAddress" })
            Check("ネイティブ関数の取得を強調 " + name, CodeRules.NativeHit("Sample", name, 0).strong, ordinary);
        Check("通常のネイティブ関数は通常表示", !CodeRules.NativeHit("Sample", "GetVersion", 0).strong, ordinary);
        Strong("関数ポインターからの変換を強調", CodeKind.NativeCode,
            "using System.Runtime.InteropServices; class A { void Bind() { var fn = Marshal.GetDelegateForFunctionPointer<Callback>(ptr); } }");
    }

    static void Scripts()
    {
        const CodeTrigger now = CodeTrigger.OnAdd;
        const CodeKind process = CodeKind.Process;
        void NoApi(string label, CodeKind kind, params string[] sources)
        {
            var result = Run(sources);
            Check(label, !result.Any(x => x.Hit.kind == kind), result);
        }
        NoApi("別メソッドの引数と混同しない", process, "using System.Diagnostics; class A { void One(Process p){} [InitializeOnLoadMethod] static void Two(){ Foo p = null; p.Start(); } }");
        NoApi("別メソッドの型省略newを混ぜない", process, "using System.Diagnostics; class A { Foo One()=>new(); void Two(){ Process p=null; } }");
        NoApi("別のブロックの同名変数", process, OnLoad("{Process p=null;} { Foo p=null; p.Start(); }"));
        Finds("同じ型の別ファイルのフィールド", process, now, "using System.Diagnostics; partial class A { static Process p; }", "[InitializeOnLoad] partial class A { static A(){ p.Start(); } }");
        Finds("別ファイルのプロパティ", process, now, "using System.Diagnostics; class B { public static Process Current {get;} }", OnLoad("B.Current.Start();",""));
        Finds("戻り値をvarで受ける", process, now, "using System.Diagnostics; [InitializeOnLoad] class A { static Process Make()=>null; static A(){ var p=Make(); p.Start(); } }");
        Finds("別ファイルの戻り値", process, now, "using System.Diagnostics; class B { public static Process Make()=>null; }", OnLoad("var p=B.Make(); p.Start();",""));
        Finds("リストの要素", process, now, OnLoad("List<Process> ps=null; ps[0].Start();"));
        Finds("型を推論するリストの要素", process, now, OnLoad("var ps=new List<Process>(); ps[0].Start();"));
        Finds("途中の名前空間の別名", process, now, OnLoad("S.Diagnostics.Process.Start(url);","using S=System;"));
        Finds("別ファイルのプロパティを変数で受ける", process, now, "using System.Diagnostics; class B { public static Process Current {get;} }", OnLoad("var p=B.Current; p.Start();",""));
        Finds("日本語に囲まれたキーワード", CodeKind.Credentials, now, OnLoad("var s=\"参照先はwallet.datです\";"));
        NoApi("同じメソッドの別ブロックで定数を混ぜない", CodeKind.SuspiciousHost, OnLoad("{const string h=\"help\";var s=\"discord.com/api/\"+h;} {const string h=\"webhooks\";}"));
        Finds("生成した値のメソッド", CodeKind.Delete, now, OnLoad("new FileInfo(\"sample\").Delete();", "using System.IO;"));
        Finds("完全修飾して生成した値", CodeKind.Delete, now, OnLoad("new System.IO.FileInfo(\"sample\").Delete();", ""));
        foreach (var fragment in new[] { "const string S=\"{\";", "/* { */", "// {", "const char C='{';", "const string S=@\"{\";" })
            Finds("条件分岐内の括弧 "+fragment, process, now, "using System.Diagnostics; [InitializeOnLoad] class A {\n#if A\n"+fragment+"\n#else\nstatic A(){ Process.Start(url); }\n#endif\n}");
        Finds("別の名前空間から入口属性が移らない", process, CodeTrigger.Unknown,
            "namespace A { [InitializeOnLoad] class X {} }", "using System.Diagnostics; namespace B { class X { static X(){ Process.Start(url); } } }");
        NoApi("別ファイルの自作型", CodeKind.Network, OnLoad("UnityWebRequest c=null; c.Get();", "using UnityEngine.Networking;"), "class UnityWebRequest { public void Get(){} }");
        NoApi("名前空間の末尾だけでは一致しない", CodeKind.Network, OnLoad("My.Networking.UnityWebRequest.Get(url);",""));
        Finds("同名の自作型があっても完全修飾したAPIは残す", CodeKind.Network, now, OnLoad("UnityEngine.Networking.UnityWebRequest.Get(url);",""), "class UnityWebRequest {}");
        Finds("自動実行", process, now, OnLoad("Process.Start(x);"));
        Finds("thisのフィールドは既知の型からたどる", process, CodeTrigger.Unknown,
            "class A { Listener listener; [InitializeOnLoadMethod] void Init(){ this.listener?.Stop(); } }",
            "using System.Diagnostics; class Other { void Stop(){ Process.Start(x); } }");
        var neighbors = "using System.Diagnostics; namespace N1 { class Helper { public static void Go(){ Process.Start(x); } } } namespace N2 { class Helper { public static void Go(){} } }";
        Finds("名前空間を指定した呼び出し", process, now, neighbors, OnLoad("N1.Helper.Go();"));
        Finds("同名の型の静的呼び出しを混ぜない", process, CodeTrigger.Unknown, neighbors, OnLoad("N2.Helper.Go();"));
        Finds("usingで指定した型のメソッド", process, now, neighbors, OnLoad("Helper.Go();","using N1;"));
        Finds("完全修飾した名前をusingより優先する", process, CodeTrigger.Unknown, neighbors, OnLoad("N2.Helper.Go();","using N1;"));
        Finds("別の型のプロパティをテストメソッドに結びつけない", process, CodeTrigger.Unknown,
            OnLoad("descriptor.Method.Invoke();"), "using System.Diagnostics; class Other { void Method(){ Process.Start(url); } }");
        Finds("自作型と同じメンバーで完全修飾したAPIは残す", process, now, OnLoad("Process.Start(a); System.Diagnostics.Process.Start(b);"), "class Process { public static void Start(string s){} }");
        Finds("別の名前空間に自作型があっても対象", process, now, "namespace Other { class Process {} }", OnLoad("Process.Start(x);"));
        Finds("別メソッドと同じ定数名", CodeKind.SuspiciousHost, now, OnLoad("const string a=\"webhooks\"; var b=\"discord.com/api/\" + a; } static void Other(){ const string a=\"help\";"));
        Finds("日本語の直後にあるURL", CodeKind.SuspiciousHost, now, OnLoad("var s=\"案内https://pastebin.com/raw/\";"));
        Finds("別ファイルの戻り値を直接使う", process, now, "using System.Diagnostics; class B { public static Process Make()=>null; }", OnLoad("B.Make().Start();",""));
        Finds("完全な名前", process, now, OnLoad("global::System.Diagnostics.Process.Start(x);", ""));
        Finds("途中までの名前", process, now, "namespace System.Foo { " + OnLoad("Diagnostics.Process.Start(x);", "") + " }");
        Finds("型の別名", process, now, OnLoad("P.Start(x);", "using P = System.Diagnostics.Process;"));
        Finds("名前空間の別名", process, now, OnLoad("D.Process.Start(x);", "using D = System.Diagnostics;"));
        Finds("using static", process, now, OnLoad("Start(x);", "using static System.Diagnostics.Process;"));
        Finds("Unicodeで書いた名前", process, now, OnLoad("Proc\\u0065ss.Start(x);"));
        Finds("@付きの名前", process, now, OnLoad("@Process.@Start(x);"));
        Finds("見えない文字を挟んだ名前", process, now, OnLoad("Pro\u200Dcess.Start(x);"));
        Finds("コメントと改行を挟む", process, now, OnLoad("Process /* a */\n . // b\n Start(x);"));
        Finds("型名を省いたnew", process, now, OnLoad("Process p = new(); p.Start();"));
        foreach (var (name, body) in new[]
                 {
                     ("取得した変数", "var p = Process.GetCurrentProcess(); p.Start();"), ("型を書いた変数", "Process p = X.Make(); p?.Start();"), ("nullを許す変数", "Process? p = X.Make(); p!.Start();"),
                     ("キャスト", "var p = (Process)X.Make(); p.Start();"), ("as", "var p = X.Make() as Process; p.Start();"), ("変数に入れない取得", "Process.GetProcessById(1).Start();"),
                     ("変数に入れないキャスト", "((Process)o).Start();"), ("変数に入れないas", "(o as System.Diagnostics.Process).Start();"), ("foreachの変数", "foreach (var p in Process.GetProcesses()) p.Start();"),
                     ("型引数", "var p = X.Make<Process>(); p.Start();"), ("変数に入れない型引数", "X.Make<Process>().Start();"),
                     ("配列", "Process[] p = X.Make(); p[0].Start();"), ("引数の型", "} static void Go(Process p) { p.Start(); } static A(int x) { Go(X.Make());"),
                 })
            Check("変数越しの起動: " + name, Run(OnLoad(body)).Any(f => f.Hit.what == "Process.Start" && f.Trigger == now), Run(OnLoad(body)));
        Finds("型引数で生成", process, now, OnLoad("Activator.CreateInstance<Process>();"));
        Finds("型情報から生成", process, now, OnLoad("Activator.CreateInstance(typeof(Process));"));
        Finds("継承した型", process, now, OnLoad("new B().Start();"), "using System.Diagnostics; class B : Process { }");
        Finds("自動プロパティの初期値", process, now, "using UnityEditor; using System.Diagnostics; [InitializeOnLoad] class A { static Process P { get; } = Process.Start(x); }");
        Finds("実体の自動プロパティの初期値", process, now, OnLoad("new B();"), "using System.Diagnostics; class B { Process P { get; set; } = Process.Start(x); }");
        foreach (var (name, use) in new[]
                 {
                     ("宣言", "B b = new();"), ("あとから代入", "B b; b = new();"), ("なければ代入", "B b = null; b ??= new();"), ("引数", "Use(new()); void Use(B b) { }"), ("配列", "B[] b = { new() };"), ("キャスト", "var b = (B)new();"),
                     ("自作の型引数", "Make<B>();} static T Make<T>() where T : new() { return new T();"), ("標準の型引数", "Activator.CreateInstance<B>();"), ("型情報", "Activator.CreateInstance(typeof(B));"),
                     ("ウィンドウ", "EditorWindow.GetWindow<B>();"),
                 })
            Finds("型の名前を直接newしない生成: " + name, process, now, OnLoad(use), "using System.Diagnostics; class B { public B() { Process.Start(x); } }");
        Finds("暗黙の型変換", process, now, OnLoad("B b = 1;"), "using System.Diagnostics; class B { public static implicit operator B(int i) { Process.Start(x); return null; } }");
        Finds("文字列の埋め込みの中", process, now, OnLoad("var s = $\"a{Process.Start(x)}b{{c}}\";"));
        Finds("入れ子の文字列の埋め込みの中", process, now, OnLoad("var s = $\"a{(b ? $\"{Process.Start(\"x\")}\" : \"}\")}\";"));
        Finds("文字列の中のコメント記号に騙されない", process, now, OnLoad("var s = \"/*\"; Process.Start(x); var e = \"*/\";"));
        Finds("逐語的文字列の終わり", process, now, OnLoad("var s = @\"\\\"; Process.Start(x);"));
        Finds("#ifの中", process, now, OnLoad("\n#if UNITY_EDITOR_WIN\nProcess.Start(x);\n#endif\n"));
        Finds("分岐で始まりだけ違うブロック", process, now, "using UnityEditor; using System.Diagnostics; [InitializeOnLoad]\n#if A\nstatic class A {\n#else\npublic static class A {\n#endif\nstatic A() { Process.Start(x); } }");
        Finds("フィールドの初期値", process, now, "using UnityEditor; using System.Diagnostics; [InitializeOnLoad] class A { static Process p = Process.Start(x); }");
        Finds("式だけのメソッド", process, now, "using UnityEditor; using System.Diagnostics; class A { [InitializeOnLoadMethod] static void B() => Process.Start(x); }");
        Finds("属性の完全な名前", process, now, "using System.Diagnostics; class A { [UnityEditor.InitializeOnLoadMethodAttribute()] static void B() { Process.Start(x); } }");
        Finds("素材の読み込み", process, now, "using System.Diagnostics; class A : UnityEditor.AssetPostprocessor { void OnPreprocessTexture() { Process.Start(x); } }");
        Finds("別のファイルのメソッド", process, now, OnLoad("B.Go();"), "using System.Diagnostics; class B { public static void Go() { C(); } static void C() { Process.Start(x); } }");
        Finds("delayCallに渡したメソッド", process, now, OnLoad("EditorApplication.delayCall += Later;") .Replace("} }", "} static void Later() { Process.Start(x); } }"));
        Finds("ラムダ式の中", process, now, OnLoad("EditorApplication.delayCall += () => { Process.Start(x); };"));
        Finds("変数を通した呼び出し", process, now, OnLoad("var b = new B(); b.Go();"), "using System.Diagnostics; class B { public void Go() { Process.Start(x); } }");
        Finds("型の初期化を使う", process, now, OnLoad("var x = B.Value;"), "using System.Diagnostics; class B { public static int Value; static B() { Process.Start(x); } }");
        Finds("継承元のメソッド", process, now, "using UnityEditor; [InitializeOnLoad] class A : B { static A() { Go(); } }", "using System.Diagnostics; class B { protected static void Go() { Process.Start(x); } }");
        Finds("インターフェース越し", process, now, OnLoad("I i = Make(); i.Go();"), "using System.Diagnostics; interface I { void Go(); } class B : I { public void Go() { Process.Start(x); } }");
        Finds("拡張メソッド", process, now, OnLoad("string s = x; s.Go();"), "using System.Diagnostics; static class B { public static void Go(this string s) { Process.Start(s); } }");
        Finds("外側の型のメソッド", process, now, "using UnityEditor; using System.Diagnostics; class B { [InitializeOnLoad] class A { static A() { Go(); } } static void Go() { Process.Start(x); } }");
        foreach (var (name, member) in new[] { ("コンストラクタ", "public A()"), ("静的コンストラクタ", "static A()"), ("GetVersion", "public override uint GetVersion()"), ("GetPostprocessOrder", "public override int GetPostprocessOrder()") })
            Finds("素材の読み込み: " + name, process, now, "using System.Diagnostics; class A : UnityEditor.AssetPostprocessor { " + member + " { Process.Start(x); } }");
        Finds("シーンの復元で作られる部品", process, CodeTrigger.OnEdit, "using System.Diagnostics; class A : MonoBehaviour { public A() { Process.Start(x); } }");
        foreach (var (name, use, member) in new[]
                 {
                     ("usingの終わり", "using (new B()) { }", "public void Dispose()"), ("foreach", "foreach (var v in new B()) { }", "public IEnumerator GetEnumerator()"),
                     ("文字列の結合", "var s = \"\" + new B();", "public override string ToString()"), ("添字", "var b = new B(); var v = b[0];", "public int this[int i]"),
                     ("デストラクタ", "new B();", "~B()"),
                 })
            Finds("名前を書かない呼び出し: " + name, process, now, OnLoad(use), "using System.Diagnostics; class B { " + member + " { Process.Start(x); } }");
        Finds("メニュー", process, CodeTrigger.OnOperation, "using System.Diagnostics; class A { [UnityEditor.MenuItem(\"A/B\")] static void B() { Process.Start(x); } }");
        Finds("ビルド", process, CodeTrigger.OnBuild, "using System.Diagnostics; class A : IPreprocessBuildWithReport { public void OnPreprocessBuild(BuildReport r) { Process.Start(x); } }");
        Finds("ビルド中のシーンの処理", process, CodeTrigger.OnBuild, "using System.Diagnostics; class A : IProcessScene { public void OnProcessScene(Scene s) { Process.Start(x); } }");
        Finds("シーンを開く", process, CodeTrigger.OnEdit, "using System.Diagnostics; [ExecuteAlways] class A : MonoBehaviour { void OnEnable() { Process.Start(x); } }");
        Finds("再生中", CodeKind.Network, CodeTrigger.OnPlay, "using UnityEngine.Networking; class A : MonoBehaviour { void Start() { UnityWebRequest.Get(u); } }");
        Finds("呼び出し元なし", process, CodeTrigger.Unknown, "using System.Diagnostics; class A { void B() { Process.Start(x); } }");
        Finds("スクリプトの書き出し", CodeKind.CodeWrite, now, OnLoad("File.WriteAllText(\"Assets/Editor/X.cs\", s);", "using System.IO;"));
        foreach (var ext in new[] { "winmd", "so", "dylib", "asmref" })
            Finds($"{ext}の書き出し", CodeKind.CodeWrite, now, OnLoad($"File.WriteAllBytes(\"Assets/Plugins/Test.{ext}\", data);", "using System.IO;"));
        Finds("FileStreamでの書き出し", CodeKind.CodeWrite, now, OnLoad("using (var f = new FileStream(\"Assets/X.cs\", FileMode.Create)) { }", "using System.IO;"));
        Finds("File.Openでの書き出し", CodeKind.CodeWrite, now, OnLoad("File.Open(\"Assets/X.dll\", FileMode.Create, FileAccess.ReadWrite);", "using System.IO;"));
        Finds("WMI", process, now, OnLoad("new ManagementClass(\"Win32_Process\");", "using System.Management;"));
        Finds("COM", CodeKind.DynamicCode, now, OnLoad("Type.GetTypeFromProgID(\"WScript.Shell\");", "using System;"));
        Finds("名前を文字列で指定", process, now, OnLoad("System.Type.GetType(\"System.Diagnostics.\" + \"Process, System\").GetMethod(\"Start\");", ""));

        Strong("分けた文字列", CodeKind.SuspiciousHost, OnLoad("const string a = \"https://discord\"; Send(a + \".com/api\" + \"/webhooks/1/x\");"));
        Strong("文字に分けた文字列", CodeKind.SuspiciousHost, OnLoad("new string(new[] { " + string.Join(",", "https://discord.com/api/webhooks/1".Select(c => $"'{c}'")) + " });"));
        Strong("文字コードにした文字列", CodeKind.SuspiciousHost, OnLoad("new byte[] { " + string.Join(", ", Encoding.ASCII.GetBytes("https://api.telegram.org/bot").Select(c => "0x" + c.ToString("x2"))) + " };"));
        Strong("Base64にした文字列", CodeKind.SuspiciousHost, OnLoad($"D(\"{Convert.ToBase64String(Encoding.UTF8.GetBytes("https://discord.com/api/webhooks/1"))}\");"));
        Strong("二重のBase64", CodeKind.SuspiciousHost, OnLoad($"D(\"{Convert.ToBase64String(Encoding.UTF8.GetBytes(Convert.ToBase64String(Encoding.UTF8.GetBytes("https://discord.com/api/webhooks/1"))))}\");"));
        Strong("string.Concatでつないだ文字列", CodeKind.SuspiciousHost, OnLoad("string.Concat(\"https://disc\", \"ord.com/api/\", \"webhooks/1\");"));
        Strong("string.Joinでつないだ文字列", CodeKind.SuspiciousHost, OnLoad("string.Join(\"/\", \"https://discord.com\", \"api\", \"webhooks\", \"1\");"));
        Strong("StringBuilderでつないだ文字列", CodeKind.SuspiciousHost, OnLoad("b.Append(\"https://disc\"); b.Append(\"ord.com/api/\"); b.Append(\"webhooks/1\");"));
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes("送信先 https://discord.com/api/webhooks/1"));
        Strong("日本語の混じったBase64", CodeKind.SuspiciousHost, OnLoad($"D(\"{encoded}\");"));
        Strong("改行の入ったBase64", CodeKind.SuspiciousHost, OnLoad($"D(\"{encoded.Insert(20, "\\n")}\");"));
        Strong("URL用の文字で書いたBase64", CodeKind.SuspiciousHost, OnLoad($"D(\"{Convert.ToBase64String(Encoding.UTF8.GetBytes("??>>https://discord.com/api/webhooks/1")).Replace('+', '-').Replace('/', '_')}\");"));
        Strong("Base64にした実行ファイル", CodeKind.Hidden, OnLoad("D(\"TVqQ" + new string('A', 201) + "\");"));
        Strong("分けたパス", CodeKind.Credentials, OnLoad("Path.Combine(a, \"Google\", \"Chrome\", \"User Data\", \"Default\");"));
        Strong("バイト列からの読み込み", CodeKind.DynamicCode, OnLoad("Assembly.Load(Convert.FromBase64String(s));", "using System.Reflection;"));
        Strong("隠したPowerShell", process, OnLoad("R(\"-nop -w hidden -enc aQBlAHgAKABuAGUAdwA=\");"));
        Strong("危険なネイティブ関数", CodeKind.NativeCode, "class A { [DllImport(\"kernel32\", EntryPoint = \"CreateRemoteThread\")] static extern int X(int a); }");
        Strong("Import Guardの記録", CodeKind.Guard, OnLoad("Path.Combine(a, \"ImportGuard\", \"approved.json\");"));
        Strong("スタートアップのフォルダ", CodeKind.Startup, OnLoad("Environment.GetFolderPath(Environment.SpecialFolder.Startup);", "using System;"));
        Finds("パソコンの名前", CodeKind.Identity, now, OnLoad("var a = Environment.UserName + SystemInfo.deviceUniqueIdentifier;", "using System; using UnityEngine;"));
        Strong("起動時の登録", CodeKind.Startup, OnLoad("K(@\"Software\\Microsoft\\Windows\\CurrentVersion\\Run\");"));

        var deep = CodeInspector.InspectFile("a.cs", Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("class A {", 100000))), null);
        Check("深い入れ子でも落ちず、読めなかったと知らせる", deep.unread.Count == 1, new List<CodeFinding>());
        deep = CodeInspector.InspectFile("a.cs", Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("$\"{", 100000))), null);
        Check("深い文字列の埋め込みでも落ちない", deep.unread.Count == 1, new List<CodeFinding>());
        foreach (var (name, source) in new[]
                 {
                     ("長い文字列", "class A { string s = \"" + string.Concat(Enumerable.Repeat("certutil", 200000)) + "\"; }"),
                     ("閉じない括弧", "class A { int b = " + new string('(', 200000) + "; }"),
                     ("入れ子の#if", string.Concat(Enumerable.Repeat("#if A\n", 100000))),
                     ("並んだ#if", string.Concat(Enumerable.Repeat("#if A\n{\n#else\n{\n#endif\n", 30000))),
                     ("多いメンバー", "class A { " + string.Concat(Enumerable.Range(0, 30000).Select(i => $"void M{i}() {{ M{i + 1}(); }} ")) + "}"),
                 })
        {
            var timer = Stopwatch.StartNew();
            Run(source);
            Check($"重くする細工で待たせない: {name}（{timer.ElapsedMilliseconds}ms）", timer.ElapsedMilliseconds < 2000, new List<CodeFinding>());
        }
    }

    static void Ordinary()
    {
        const string client = "using System.Diagnostics; class Client { public Client() { Process.Start(url); } public static void Reset() {} }";
        Finds("静的メソッドだけなら実体の生成時に動く処理は未到達", CodeKind.Process, CodeTrigger.Unknown, OnLoad("Client.Reset();"), client);
        Finds("明示的な生成では実体の初期化をたどる", CodeKind.Process, CodeTrigger.OnAdd, OnLoad("new Client();"), client);
        Quiet("型情報の取得で実体は生成されない", OnLoad("var t = typeof(Client);"), client);
        foreach (var (name, body) in new[]
                 {
                     ("変数", "Client c = null;"), ("キャスト", "var c = (Client)o;"), ("標準の型の型引数", "var l = new List<Client>(); Dictionary<string, Client> d = null;"), ("フィールド", "} static Client c; static void F() {"),
                     ("ほかの型の省略したnew", "Foo f = new(); Client c = null;"), ("型引数の制約", "} static void F<T>(Client c) where T : class, new() {"),
                 })
            Quiet("型の名前を書くだけでは生成されない: " + name, OnLoad(body), client);
        Quiet("ほかの型の省略したnewで外部の型を生成扱いにしない", OnLoad("Foo f = new(); Process p = null;"));
        Quiet("値を作らないメソッドの型引数", OnLoad("return UniTask.FromCanceled<Process>(token);"));
        var cookie = Run(OnLoad("var c = ApiCredentials.GetAuthTokenCookie(); Use(c.Name);", "using VRC.Core;"));
        Check("静的な型から得た値は別の型とみなす", cookie.Count == 1 && cookie[0].Hit.what == "ApiCredentials.GetAuthTokenCookie", cookie);
        Quiet("別の型の変数", OnLoad("Foo p = X.Make(); p.Start(); var q = Foo.GetCurrentProcess(); q.Start();"));
        Quiet("メソッド名の取得で実行扱いにしない", OnLoad("var label = nameof(Process.Start);"));
        Finds("名前空間を付けた生成でも初期化をたどる", CodeKind.Process, CodeTrigger.OnAdd,
            OnLoad("new Tools.Client();"), "namespace Tools { " + client + " }");
        Finds("同名の入れ子型が別ファイルにあっても経路の探索を終える", CodeKind.Process, CodeTrigger.Unknown,
            "namespace P { class B { class A { [InitializeOnLoadMethod] static void Init() { Work(); } } } }",
            "namespace Q { class A { class B {} } }",
            "using System.Diagnostics; class Other { void Work() { Process.Start(url); } }");
        Finds("型を省略した生成でも初期化をたどる", CodeKind.Process, CodeTrigger.OnAdd, OnLoad("Client c = new();"), client);
        Finds("静的メソッドでは型の初期化をたどる", CodeKind.Process, CodeTrigger.OnAdd, OnLoad("Client.Reset();"),
            "using System.Diagnostics; class Client { static Client() { Process.Start(url); } public static void Reset() {} }");
        Quiet("コメントと説明文", "using System.Diagnostics; [InitializeOnLoad] class A { /* Process.Start(x) */ static A() { // Process.Start(x)\n Debug.Log(\"Process.Start(x) と Assembly.Load\"); } }");
        Quiet("同じ名前の自作の型", OnLoad("Process.Start(x);", "using Foo;") + " class Process { public static void Start(int x) { } }");
        Quiet("似た名前の別のメソッド", OnLoad("Process.GetCurrentProcess(); foo.Start(); client.Add(x);"));
        Quiet("名前を書いたAssembly.Load", OnLoad("Assembly.Load(\"UnityEditor\").GetType(\"UnityEditor.X\");", "using System.Reflection;"));
        Quiet("メニューから開くURL", "class A { [MenuItem(\"A\")] static void B() { Application.OpenURL(\"https://example.com/\"); } }");
        Quiet("メニューからの通信", "using UnityEngine.Networking; class A { [MenuItem(\"A\")] static void B() { UnityWebRequest.Get(\"https://example.com/\"); } }");
        Quiet("自動実行とメニューが同じクラスにある", "using System.Diagnostics; using UnityEditor; [InitializeOnLoad] class A { static A() { EditorPrefs.GetBool(\"a\"); } [MenuItem(\"A\")] static void B() { Process.Start(x); } }");
        Quiet("型の違う変数の同じ名前のメソッド", OnLoad("List<int> list = null; list.Add(1);"), "using System.Diagnostics; class B { void Add(int x) { Process.Start(x); } }");
        Quiet("自動実行の設定の保存", OnLoad("File.WriteAllText(\"ProjectSettings/Foo.json\", s); Directory.GetFiles(\"Assets\");", "using System.IO;"));
        Quiet("ただの数値の配列とGUID", "class A { int[] a = { 77, 91, 0, 1, 2, 3, 4, 5 }; string g = \"0123456789abcdef0123456789abcdef\"; char[] c = { 'a', 'b', 'c', 'd', 'e', 'f', 'g' }; }");
        var reading = OnLoad("new FileStream(\"Assets/X.cs\", FileMode.Open, FileAccess.Read); File.Open(\"Assets/X.cs\", FileMode.Open, FileAccess.Read);", "using System.IO;");
        Check("読むだけなら書き込みにしない", Run(reading).Count == 0, Run(reading));
        Quiet("普通の英文をBase64と取り違えない", OnLoad("var s = \"TVs are great and this sentence keeps going without any punctuation so that it gets quite long indeed\";"));
        Quiet("型名の文字列", OnLoad("var s = \"System.Type, mscorlib\"; var t = \"System.Activator\";"));
        Quiet("関係のないURLと文字列", OnLoad("var s = \"https://example.com/\"; var t = \"discord\"; var u = \"api\";"));
        Strong("手元ではない172の接続先", CodeKind.SuspiciousHost, OnLoad("var s = \"http://172.32.0.5/\";"));
        Quiet("手元の通信先", OnLoad("var s = \"http://127.0.0.1:8080/\"; var l = \"http://192.168.0.2/\"; var m = \"http://172.16.0.5/\"; var n = \"http://172.31.0.5/\";"));
    }

    // このテスト自身のDLLを読ませる。C#のコンパイラが作る形（ラムダ式・イテレータ・非同期）もここで確かめる
    static void Dll()
    {
        var path = typeof(Program).Assembly.Location;
        var bytes = File.ReadAllBytes(path);
        var report = CodeInspector.InspectFile(path, bytes, null);
        var found = CodeInspector.Combine(new[] { ("a.dll", report) });
        void Is(string name, CodeKind kind, CodeTrigger trigger, string where) =>
            Check("DLL: " + name, found.Any(f => f.Hit.kind == kind && f.Trigger == trigger && f.Where.StartsWith(where, StringComparison.Ordinal)), found.Where(f => f.Where.StartsWith("Sample", StringComparison.Ordinal)).ToList());
        Is("型の初期化からの呼び出し", CodeKind.Process, CodeTrigger.OnAdd, "SampleCalled.Go");
        Is("型ハンドルによる初期化", CodeKind.Identity, CodeTrigger.OnAdd, "SampleSettings");
        Is("ジェネリック型の初期化", CodeKind.Identity, CodeTrigger.OnAdd, "SampleGenericSettings");
        Is("JSONの型引数の初期化", CodeKind.Identity, CodeTrigger.OnAdd, "SampleJsonPalette");
        Is("XMLの対象型の初期化", CodeKind.Identity, CodeTrigger.OnAdd, "SampleXmlPalette");
        Is("型引数やXMLの準備だけでは初期化しない", CodeKind.Identity, CodeTrigger.Unknown, "SampleShade");
        Is("ラムダ式", CodeKind.Network, CodeTrigger.OnAdd, "SampleLoad");
        Is("イテレータ", CodeKind.Registry, CodeTrigger.OnAdd, "SampleCalled.Iterate");
        Is("非同期メソッド", CodeKind.Credentials, CodeTrigger.OnAdd, "SampleCalled.Wait");
        Is("インターフェース越し", CodeKind.Delete, CodeTrigger.OnAdd, "SampleImplementation.Act");
        Is("インデクサの読み取り", CodeKind.Identity, CodeTrigger.OnAdd, "SampleRead.get_Item");
        Is("読み取りでは書き込まない", CodeKind.Identity, CodeTrigger.Unknown, "SampleRead.set_Item");
        Is("インデクサへの書き込み", CodeKind.Identity, CodeTrigger.OnAdd, "SampleWrite.set_Item");
        Is("書き込みでは読み取らない", CodeKind.Identity, CodeTrigger.Unknown, "SampleWrite.get_Item");
        Is("生成だけでインデクサは呼ばない", CodeKind.Identity, CodeTrigger.Unknown, "SampleNotIndexed.get_Item");
        Is("無関係な同名メソッド", CodeKind.Process, CodeTrigger.Unknown, "SampleOther.Act");
        Is("基底クラスから継承した実装", CodeKind.Process, CodeTrigger.OnAdd, "SampleInherited.Act");
        Is("引数の異なる同名メソッド", CodeKind.Process, CodeTrigger.Unknown, "SampleOverload.Act");
        Is("ジェネリック型の明示的な実装", CodeKind.Process, CodeTrigger.OnAdd, "SampleExplicitGeneric.");
        Is("明示的な実装", CodeKind.Process, CodeTrigger.OnAdd, "SampleExplicit.ISample.Act");
        Is("ジェネリックインターフェース", CodeKind.Process, CodeTrigger.OnAdd, "SampleRenderer.Render");
        Is("ジェネリック基底型からの仮想呼び出し", CodeKind.Process, CodeTrigger.OnAdd, "SampleView.Draw");
        Is("別の仮想スロット", CodeKind.Process, CodeTrigger.Unknown, "SampleHidden.Draw");
        foreach (var type in new[] { "SampleDisposed", "SampleExplicitlyDisposed", "SamplePrinted", "SampleFinalized" })
            Is("名前を書かない呼び出し " + type, CodeKind.Process, CodeTrigger.OnAdd, type);
        Is("つないだ文字列", CodeKind.SuspiciousHost, CodeTrigger.OnAdd, "SampleLoad");
        Is("FileStreamでの書き出し", CodeKind.CodeWrite, CodeTrigger.Unknown, "SampleStream.Write");
        Check("DLL: 読むだけなら書き込みにしない", !found.Any(f => f.Where.StartsWith("SampleStream.Read", StringComparison.Ordinal)), found);
        Is("スタートアップのフォルダ", CodeKind.Startup, CodeTrigger.Unknown, "SampleUnused.Go");
        Is("呼び出し元なし", CodeKind.DynamicCode, CodeTrigger.Unknown, "SampleUnused.Go");
        Check("DLL: すべて読めた", report.unread.Count == 0, found);
        var calls = found.Where(f => f.Where.StartsWith("SampleCalls.", StringComparison.Ordinal)).ToList();
        Check("DLLで受け取ったクライアントの通信を表示する", calls.Any(f => f.Hit.what == "WebClient.DownloadString" && f.Hit.kind == CodeKind.Network), calls);
        Check("DLLの起動設定は書き込みだけを表示する", calls.Count(f => f.Hit.kind == CodeKind.Process) == 1
            && calls.Any(f => f.Where == "SampleCalls.Set" && f.Hit.what == "ProcessStartInfo.Arguments"), calls);
        foreach (var name in new[] { "Methods", "Constructors", "Create", "CreateByName", "Dispatch" })
            Check("DLLの動的呼び出し " + name, calls.Any(f => f.Where == "SampleCalls." + name && f.Hit.kind == CodeKind.Reflection && !f.Attention), calls);
        Check("DLLの一覧取得と型指定の生成だけでは動的呼び出しにしない", !calls.Any(f => f.Where == "SampleCalls.Ordinary" && f.Hit.kind == CodeKind.Reflection), calls);
        Check("DLL: バイト列からの読み込みだけを強調する", found.Count(f => f.Hit.kind == CodeKind.DynamicCode && f.Hit.strong && f.Where.StartsWith("SampleUnused", StringComparison.Ordinal)) == 1, found);

        // 壊したDLLでも例外を外へ出さず、止まらない
        var random = new Random(1);
        var timer = Stopwatch.StartNew();
        for (var i = 0; i < 300; i++)
        {
            var copy = (byte[])bytes.Clone();
            for (var k = 0; k < 20; k++) copy[random.Next(copy.Length)] = (byte)random.Next(256);
            CodeInspector.InspectFile("a.dll", i % 3 == 0 ? copy.Take(random.Next(copy.Length)).ToArray() : copy, null);
        }
        Check($"DLL: 壊れていても止まらない（{timer.ElapsedMilliseconds}ms）", timer.ElapsedMilliseconds < 30000, new List<CodeFinding>());
        var truncated = CodeInspector.InspectFile("short.dll", bytes.Take(256).ToArray(), null);
        Check("DLL: 途中で切れたヘッダーを検出なしにしない", truncated.unread.Count > 0, found);
        var largeMeta = CodeInspector.InspectFile("sample.dll", bytes, new byte[CodeInspector.MaxTextBytes + 1]);
        Check("DLL: 大きすぎるメタデータを明示する", largeMeta.unread.Any(s => s.Contains("上限")), found);
    }

    // 最初のメソッドの直前で予算が尽きるよう、リソースや明示実装を含まない最小のDLLを作る。
    static void ExactBudget()
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("Tiny.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddTypeDefinition(0, default, metadata.GetOrAddString("<Module>"), default,
            MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        var il = new BlobBuilder();
        var body = new BlobBuilder();
        var encoder = new InstructionEncoder(body);
        encoder.OpCode(ILOpCode.Ret);
        var offset = new MethodBodyStreamEncoder(il).AddMethodBody(encoder);
        metadata.AddMethodDefinition(System.Reflection.MethodAttributes.Static, 0, metadata.GetOrAddString("Run"),
            metadata.GetOrAddBlob(new byte[] { 0, 0, 1 }), offset, MetadataTokens.ParameterHandle(1));
        var image = new BlobBuilder();
        new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(metadata), il).Serialize(image);
        var bytes = image.ToArray();
        var sections = BitConverter.ToUInt16(bytes, BitConverter.ToInt32(bytes, 60) + 6);
        // CLIヘッダーを2回、メタデータを1回参照。メソッド本体はセクション探索とretの1命令。
        var shortReport = new FileReport();
        AssemblyReader.Read(bytes, shortReport, sections * 3);
        var full = new FileReport();
        AssemblyReader.Read(bytes, full, sections * 4 + 1);
        Check("DLL: 予算ちょうどで未読の本体があれば明示する", shortReport.incomplete && shortReport.unread.Any(x => x.Contains("解析量")), new List<CodeFinding>());
        Check("DLL: 最後の命令で予算が尽きても完読なら警告しない", !full.incomplete && full.unread.Count == 0, new List<CodeFinding>());
    }

    static void Others()
    {
        ExactBudget();
        // 正規表現の選択肢ごとに、事前の絞り込みでも候補から外れないことを確かめる。
        void TextCases(CodeKind kind, params string[] examples)
        {
            var missing = examples.Where(s => !CodeRules.TextHits(s, 0).Any(h => h.kind == kind)).ToArray();
            Check($"文字列の絞り込み {kind}（未検出: {string.Join(", ", missing)}）", missing.Length == 0, new List<CodeFinding>());
        }
        TextCases(CodeKind.Credentials, "/User Data", "Login Data", "logins.json", "key4.db", "cookies.sqlite",
            "Local Storage/leveldb", "DiscordPTB/Local", "wallet.dat", "nkbihfbeogaeaoehlefnkodbefgpgknn", "/.ssh",
            "id_rsa", "loginusers.vdf", "authcookie_", "api/1/auth/user", "Telegram Desktop/tdata", "/Exodus/");
        TextCases(CodeKind.Startup, "CurrentVersion/Run", "Image File Execution Options", "Windows Defender/Exclusions",
            "Add-MpPreference", "Start Menu/Programs/Startup", "schtasks /create", "LaunchAgents/");
        TextCases(CodeKind.Guard, "ImportGuard/approved.json", "PackageQuarantine");
        TextCases(CodeKind.Install, "Packages/manifest.json");
        TextCases(CodeKind.Process, "CMD.EXE", "pwsh -", "cmd /", "/bin/sh", "-enc ABCDEFGHIJKLMNOP", ".DownloadData(",
            "Invoke-Expression", "IEX(", "-w hidden", "certutil -decode", "mshta http");
        TextCases(CodeKind.SuspiciousHost, "discord.com/api/webhooks", "api.telegram.org", "pastebin.com/raw", "transfer.sh",
            "gofile.io", "webhook.site", "ngrok.app", "trycloudflare.com", "cdn.discordapp.com/attachments", "//bit.ly/", "https://192.0.2.1");
        TextCases(CodeKind.Host, "https://example.org", "wss://localhost", "ftp://example.org", "説明 https://example.org");
        var dense = CodeInspector.InspectFile("dense.cs", Encoding.UTF8.GetBytes(new string(';', 610000)), null);
        var normal = CodeInspector.InspectFile("normal.cs", Encoding.UTF8.GetBytes(OnLoad("Process.Start(url);")), null);
        var mixed = CodeInspector.Combine(new[] { ("dense.cs", dense), ("normal.cs", normal) });
        Check("字句数の上限を超えたファイルを明示し、別のファイルは通常どおり調べる",
            dense.unread.Any(s => s.Contains("上限")) && normal.unread.Count == 0 &&
            mixed.Any(f => f.File == "normal.cs" && f.Hit.kind == CodeKind.Process && f.Trigger == CodeTrigger.OnAdd), mixed);
        var repeated = "string part = \"" + new string('a', 16384) + "\"; var all = " + string.Join("+", Enumerable.Repeat("part", 520)) + ";";
        var folded = CodeInspector.InspectFile("constants.cs", Encoding.UTF8.GetBytes(repeated), null);
        Check("展開後の定数の総量を制限する", folded.unread.Any(s => s.Contains("上限")), mixed);
        List<CodeFinding> One(string name, string text, string meta = null) =>
            CodeInspector.Combine(new[] { (name, CodeInspector.InspectFile(name, Encoding.UTF8.GetBytes(text), meta == null ? null : Encoding.UTF8.GetBytes(meta))) });
        var found = One("Packages/manifest.json", "{ \"dependencies\": { \"a\": \"1.0.0\", \"b\": \"https://example.com/b.git\" } }");
        Check("依存先のURL", found.Count == 1 && found[0].Hit.kind == CodeKind.Install, found);
        found = One("Packages/a/package.json", "{ \"license\": \"https://example.com\", \"dependencies\": { \"a\": \"1.0.0\" } }");
        Check("説明のURLは取得先にしない", found.Count == 0, found);
        found = One("Assets/csc.rsp", "-define:A\n-analyzer:Assets/x.dll");
        Check("アナライザーの追加とシンボルの定義", found.Count == 2 && found.Any(f => f.Attention && f.Hit.what.Contains("Assets/x.dll"))
            && found.Any(f => !f.Attention && f.Hit.what.Contains("A")), found);
        found = One("Assets/csc.rsp", "@Assets/extra.txt @\"Assets/My Rules/a.rsp\" @ \"other file.rsp\" \"@Assets/quoted file.txt\"\n" +
            "/unsafe -unsafe+ /unsafe- /define:A -d:\"B;C\" /d:D\n# /unsafe @ignored\n-unsafeOther");
        Check("応答ファイルの読み込みだけを強調する", found.Count == 10 && found.All(f => f.Hit.kind == CodeKind.CompilerSettings && f.Trigger == CodeTrigger.OnAdd)
            && found.Count(f => f.Attention) == 4 && new[] { "Assets/extra.txt", "Assets/My Rules/a.rsp", "other file.rsp", "Assets/quoted file.txt" }
                .All(path => found.Any(f => f.Attention && f.Hit.what.Contains(path)))
            && found.Any(f => f.Hit.what.Contains("B;C")), found);
        found = One("Assets/csc.rsp", "-analyzer:\"Assets/My Tools/Check.dll\"");
        Check("空白を含むアナライザーのパスを省略しない", found.Count == 1 && found[0].Hit.what.Contains("Assets/My Tools/Check.dll"), found);
        found = One("Assets/csc.rsp", "-nowarn:0649\n-r:System.Drawing.dll");
        Check("参照の追加は強調しない", !found.Any(f => f.Attention), found);
        found = One("Assets/a.dll", "x", "labels:\n- RoslynAnalyzer\nPluginImporter:\n");
        Check("アナライザーのラベル", found.Any(f => f.Hit.kind == CodeKind.CompilerSettings && f.Attention), found);
        var program = File.ReadAllBytes(typeof(Program).Assembly.Location);
        foreach (var ext in new[] { ".cs", ".rsp", ".so", ".dylib", ".json", ".asmdef", ".png" })
            Check($"{ext}に見せかけた実行ファイル", CodeInspector.InspectFile("Assets/a" + ext, program, null).members.Any(m => m.hits.Any(h => h.kind == CodeKind.Hidden && h.strong)), new List<CodeFinding>());
        var large = CodeInspector.InspectFile("Assets/a.cs", Encoding.UTF8.GetBytes(new string(' ', 4 * 1024 * 1024 + 1)), null);
        Check("大きすぎるスクリプトは、読んでいないと知らせる", large.unread.Count == 1, new List<CodeFinding>());
        foreach (var gap in new[] { "\n", " ", "- ", "-\n" })
        {
            var timer = Stopwatch.StartNew();
            One("Assets/a.dll", "x", string.Concat(Enumerable.Repeat(gap, 1000000)));
            Check($"重くする.metaで待たせない（{timer.ElapsedMilliseconds}ms）", timer.ElapsedMilliseconds < 2000, new List<CodeFinding>());
        }
    }

    // 上限を超えさせて検出を隠す細工をしても、読めた分の検出と強調が残り、ほかのファイルの解析も続く
    // 呼び出しの書き方を変えて、すぐ動く処理を「いつ動くかは不明」に見せられないこと
    static void Routes()
    {
        (string, FileReport) Script(string name, string text) => (name, CodeInspector.InspectFile(name, Encoding.UTF8.GetBytes(text), null));
        const string run = "using System.Diagnostics; class B { public static void Run() { Process.Start(x); } } class E { public E() { Process.Start(x); } }";
        bool Starts(List<CodeFinding> found, bool attention) => found.Any(f => f.Hit.what == "Process.Start" && f.Attention) == attention;
        foreach (var call in new[]
                 {
                     "typeof(B).GetMethod(\"Run\").Invoke(null, null);", "typeof(B).GetMethod(nameof(B.Run)).Invoke(null, null);", "Type.GetType(\"B, Assembly-CSharp-Editor\").GetMethod(\"Run\").Invoke(null, null);",
                     "((Action)Delegate.CreateDelegate(typeof(Action), typeof(B), \"Run\"))();", "Activator.CreateInstance(Type.GetType(\"E\"));", "dynamic d = Make(); d.Run();",
                 })
        {
            var found = CodeInspector.Combine(new[] { Script("a.cs", OnLoad(call)), Script("b.cs", run) });
            Check("文字列や型の分からない値からの呼び出し: " + call, Starts(found, true), found);
        }
        foreach (var call in new[] { "typeof(Other).GetMethod(\"Run\");", "Log(\"Run\");", "typeof(B).GetMethod(\"Else\");" })
        {
            var found = CodeInspector.Combine(new[] { Script("a.cs", OnLoad(call)), Script("b.cs", run) });
            Check("関係のない文字列はつながない: " + call, Starts(found, false), found);
        }

        var many = string.Concat(Enumerable.Range(0, 6).Select(i => $"class D{i} {{ public void Run() {{ }} }} "));
        var crowded = CodeInspector.Combine(new[] { Script("a.cs", OnLoad("var x = Make(); x.Run();")), Script("b.cs", run + many) });
        Check("同じ名前が多くてつなげない呼び出しは、強調せずに印を付ける", Starts(crowded, false) && crowded.Any(f => f.Hit.what == "Process.Start" && f.Ambiguous), crowded);
        crowded = CodeInspector.Combine(new[] { Script("a.cs", OnLoad("Log();")), Script("b.cs", run + many) });
        Check("呼ばれていなければ印を付けない", !crowded.Any(f => f.Ambiguous), crowded);

        var bytes = File.ReadAllBytes(typeof(Program).Assembly.Location);
        List<CodeFinding> WithDll(string script) => CodeInspector.Combine(new[] { Script("a.cs", script), ("a.dll", CodeInspector.InspectFile("a.dll", bytes, null)) });
        bool Reached(List<CodeFinding> found, string where) => found.Any(f => f.File == "a.dll" && f.Hit.kind == CodeKind.Process && f.Where.StartsWith(where, StringComparison.Ordinal) && f.Trigger == CodeTrigger.OnAdd && f.Attention);
        foreach (var (name, body, where) in new[]
                 {
                     ("静的メソッド", "LinkTool.Run();", "LinkTool.Hidden"),
                     ("別のメソッド越し", "Helper.Go(); } } class Helper { public static void Go() { LinkTool.Run();", "LinkTool.Hidden"),
                     ("生成", "new LinkMade();", "LinkMade"),
                     ("継承した名前", "var d = new LinkDerived(); d.Inherited();", "LinkBase.Inherited"),
                     ("インターフェース", "ILink l = Make(); l.Through();", "LinkImplementation.Through"),
                     ("拡張メソッド", "string s = Make(); s.LinkExtend();", "LinkExtensions.LinkExtend"),
                     ("プロパティ", "var v = LinkTool.Value;", "LinkTool.get_Value"),
                     ("シングルトン", "LinkSingle.Instance.Single();", "LinkSingle.Single"),
                     ("文字列", "typeof(LinkTool).GetMethod(\"Run\").Invoke(null, null);", "LinkTool.Hidden"),
                 })
        {
            var found = WithDll(OnLoad(body));
            Check("スクリプトからDLL: " + name, Reached(found, where), found.Where(f => f.Where.StartsWith("Link", StringComparison.Ordinal)).ToList());
        }
        var derived = WithDll("class Child : LinkBase { } " + OnLoad("new Child().Inherited();"));
        Check("スクリプトからDLL: スクリプトの型が継承したメソッド", Reached(derived, "LinkBase.Inherited"), derived.Where(f => f.Where.StartsWith("Link", StringComparison.Ordinal)).ToList());
        var menu = WithDll("class M { [MenuItem(\"a\")] static void Go() { LinkTool.Run(); } }");
        Check("スクリプトからDLL: メニューから呼ぶだけなら強調しない", menu.Any(f => f.Where.StartsWith("LinkTool.Hidden", StringComparison.Ordinal) && f.Trigger == CodeTrigger.OnOperation && !f.Attention) , menu.Where(f => f.Where.StartsWith("Link", StringComparison.Ordinal)).ToList());
        var unrelated = WithDll(OnLoad("LinkTool.Nothing(); File.Run(); List<LinkMade> l;"));
        Check("スクリプトからDLL: 触れていないメソッドはつながない", !unrelated.Any(f => f.Where.StartsWith("Link", StringComparison.Ordinal) && f.Trigger == CodeTrigger.OnAdd && !f.Where.StartsWith("LinkNamed", StringComparison.Ordinal)), unrelated.Where(f => f.Where.StartsWith("Link", StringComparison.Ordinal)).ToList());
        Check("DLLの中だけの、文字列で名前を渡す呼び出し", Reached(unrelated, "LinkNamed.Target"), unrelated.Where(f => f.Where.StartsWith("Link", StringComparison.Ordinal)).ToList());

        List<CodeFinding> One(string body) => CodeInspector.Combine(new[] { Script("a.cs", OnLoad(body, "using System.IO; using UnityEditor; using UnityEngine;")) });
        bool Writes(List<CodeFinding> found, string path) => found.Any(f => f.Hit.kind == CodeKind.CodeWrite && f.Hit.what == path && f.Attention);
        var write = One("var log = \"dummy.exe\"; File.WriteAllText(\"Assets/Real.cs\", log);");
        Check("書き出し先をほかの文字列と取り違えない", Writes(write, "Assets/Real.cs"), write);
        write = One("File.WriteAllText(\"log.txt\", \"see tool.exe\");");
        Check("書き出し先がコードでなければ、コードの書き出しにしない", !write.Any(f => f.Hit.kind == CodeKind.CodeWrite), write);
        write = One("var to = \"Assets/Real.cs\"; File.WriteAllText(to, x);");
        Check("書き出し先が変数なら、同じメソッドの文字列から探す", Writes(write, "Assets/Real.cs"), write);
        write = One("File.Copy(\"a.txt\", \"Assets/Real.cs\");");
        Check("コピーは2つ目の引数が書き出し先", Writes(write, "Assets/Real.cs"), write);
        write = One("AssetDatabase.MoveAsset(\"Assets/a.txt\", \"Assets/a.cs\");");
        Check("アセットの拡張子を変えてコードにする", Writes(write, "Assets/a.cs"), write);
        write = One("Application.OpenURL(\"file:///C:/a.exe\");");
        Check("ブラウザ用のAPIでパソコンの中のファイルを開く", write.Any(f => f.Hit.kind == CodeKind.Process && f.Attention), write);
        write = One("Application.OpenURL(\"https://example.com/\");");
        Check("ページを開くだけなら起動にしない", !write.Any(f => f.Hit.kind == CodeKind.Process), write);
    }

    static (string, FileReport) Source(string name, string text) => (name, CodeInspector.InspectFile(name, Encoding.UTF8.GetBytes(text), null));

    // すぐ動く処理が読み込んだり作ったりした値の、Unityが自動で呼ぶメソッド
    static void Callbacks()
    {
        const string head = "using System.Diagnostics; using UnityEngine; using UnityEditor; ";
        string Asset(string method) => head + "class Data : ScriptableObject { " + method + " { Process.Start(x); } }";
        bool Now(List<CodeFinding> found) => found.Any(f => f.Hit.what == "Process.Start" && f.Trigger == CodeTrigger.OnAdd && f.Attention);
        void Case(string name, bool now, string load, string asset)
        {
            var found = CodeInspector.Combine(new[] { Source("a.cs", OnLoad(load)), Source("b.cs", asset) });
            Check("自動で呼ばれるメソッド: " + name, Now(found) == now && found.Any(f => f.Hit.what == "Process.Start"), found);
        }
        foreach (var method in new[] { "public void OnAfterDeserialize()", "void OnValidate()", "void Awake()", "void OnEnable()" })
            Case(method, true, "AssetDatabase.LoadAssetAtPath<Data>(p);", Asset(method));
        foreach (var load in new[]
                 {
                     "AssetDatabase.LoadAssetAtPath<Object>(p);", "AssetDatabase.LoadAssetAtPath(p, typeof(Data));", "AssetDatabase.LoadMainAssetAtPath(p);", "var t = AssetDatabase.LoadMainAssetAtPath(p) as Texture;",
                     "Resources.Load(\"a\");", "Resources.LoadAll<ScriptableObject>(\"\");", "ScriptableObject.CreateInstance<Data>();", "EditorSceneManager.OpenScene(p);",
                 })
            Case(load, true, load, Asset("void OnEnable()"));
        foreach (var load in new[] { "", "AssetDatabase.LoadAssetAtPath<Texture2D>(p);", "Resources.Load<StyleSheet>(p);", "loader.Load(p);", "AssetDatabase.LoadAssetAtPath<Other>(p); } } class Other : ScriptableObject { void OnEnable() {" })
            Case("関係のない読み込み " + load, false, load, Asset("void OnEnable()"));
        Case("別の型の自作メソッド", false, "AssetDatabase.LoadAssetAtPath<Data>(p);", Asset("public void Run()"));
        Case("再生中だけ動くメソッド", false, "AssetDatabase.LoadAssetAtPath<GameObject>(p);", head + "class Data : MonoBehaviour { void Awake() { Process.Start(x); } }");
        Case("編集中も動くメソッド", true, "AssetDatabase.LoadAssetAtPath<GameObject>(p);", head + "[ExecuteAlways] class Data : MonoBehaviour { void Awake() { Process.Start(x); } }");
        Case("開いたウィンドウ", true, "EditorWindow.GetWindow<Win>();", head + "class Win : EditorWindow { void OnEnable() { Process.Start(x); } }");
        Case("開かないウィンドウ", false, "", head + "class Win : EditorWindow { void OnEnable() { Process.Start(x); } }");
    }

    static readonly PersistedAssemblyBuilder UnityStub = new PersistedAssemblyBuilder(new AssemblyName("UnityEditor.CoreModule"), typeof(object).Assembly);
    static byte[] Library(string name, Action<ModuleBuilder> define)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        define(assembly.DefineDynamicModule(name));
        using var stream = new MemoryStream();
        assembly.Save(stream);
        return stream.ToArray();
    }

    static MethodBuilder Method(TypeBuilder type, string name, Action<ILGenerator> body, bool isStatic = true)
    {
        var method = name == ".cctor" ? null : type.DefineMethod(name, MethodAttributes.Public | (isStatic ? MethodAttributes.Static : MethodAttributes.HideBySig));
        var il = method == null ? type.DefineTypeInitializer().GetILGenerator() : method.GetILGenerator();
        body(il);
        il.Emit(OpCodes.Ret);
        return method;
    }

    static void BetweenDlls()
    {
        var start = typeof(Process).GetMethod("Start", new[] { typeof(string) });
        void Start(ILGenerator il) { il.Emit(OpCodes.Ldstr, "x"); il.Emit(OpCodes.Call, start); il.Emit(OpCodes.Pop); }
        var stub = UnityStub.DefineDynamicModule("UnityEditor.CoreModule");
        var scriptable = stub.DefineType("UnityEngine.ScriptableObject", TypeAttributes.Public);
        scriptable.DefineDefaultConstructor(MethodAttributes.Public);
        scriptable.CreateType();
        var database = stub.DefineType("UnityEditor.AssetDatabase", TypeAttributes.Public);
        var load = database.DefineMethod("LoadAssetAtPath", MethodAttributes.Public | MethodAttributes.Static);
        load.DefineGenericParameters("T");
        load.GetILGenerator().Emit(OpCodes.Ret);
        var loadMain = Method(database, "LoadMainAssetAtPath", il => { });
        database.CreateType();

        MethodBuilder run = null;
        TypeBuilder data = null;
        byte[] Second(string name) => Library(name, m =>
        {
            var tool = m.DefineType("Far.Tool", TypeAttributes.Public);
            run = Method(tool, "Run", Start);
            Method(tool, "Unused", Start);
            tool.CreateType();
            data = m.DefineType("Far.Data", TypeAttributes.Public, scriptable);
            data.DefineDefaultConstructor(MethodAttributes.Public);
            Method(data, "OnEnable", Start, false);
            data.CreateType();
        });
        var second = Second("Second");
        byte[] First(Action<ILGenerator> body) => Library("First", m =>
        {
            var type = m.DefineType("Entry", TypeAttributes.Public);
            type.SetCustomAttribute(new CustomAttributeBuilder(typeof(InitializeOnLoadAttribute).GetConstructor(Type.EmptyTypes), new object[0]));
            Method(type, ".cctor", body);
            type.CreateType();
        });
        (string, FileReport) File(string name, byte[] bytes) => (name, CodeInspector.InspectFile(name, bytes, null));
        bool Now(List<CodeFinding> found, string file, string where) => found.Any(f => f.File == file && f.Where == where && f.Hit.what == "Process.Start" && f.Trigger == CodeTrigger.OnAdd && f.Attention);

        var calling = First(il => il.Emit(OpCodes.Call, run));
        var found = CodeInspector.Combine(new[] { File("a.dll", calling), File("b.dll", second) });
        Check("DLLから別のDLL", Now(found, "b.dll", "Tool.Run") && !Now(found, "b.dll", "Tool.Unused") && !Now(found, "b.dll", "Data.OnEnable"), found);
        found = CodeInspector.Combine(new[] { File("b.dll", second) });
        Check("DLLが1つだけなら、呼び出し元は分からないまま", !Now(found, "b.dll", "Tool.Run"), found);

        const string script = "using System.Diagnostics; namespace Far { public class Tool { public static void Run() { Helper.Go(); } public static void Unused() { Process.Start(x); } } class Helper { public static void Go() { Process.Start(x); } } }";
        found = CodeInspector.Combine(new[] { File("a.dll", calling), Source("b.cs", script) });
        Check("DLLからスクリプト", Now(found, "b.cs", "Helper.Go") && !Now(found, "b.cs", "Tool.Unused"), found);
        found = CodeInspector.Combine(new[] { File("a.dll", calling), Source("b.cs", script.Replace("namespace Far", "namespace Near")) });
        Check("名前空間の違う型へはつながない", !Now(found, "b.cs", "Helper.Go"), found);
        found = CodeInspector.Combine(new[] { File("a.dll", calling), Source("b.cs", "namespace Far { public class Tool { public static void Run() { Last.Go(); } } }"), File("c.dll", Library("Third", m =>
        {
            var type = m.DefineType("Last", TypeAttributes.Public);
            Method(type, "Go", Start);
            type.CreateType();
        })) });
        Check("DLL、スクリプト、DLLの順に続く呼び出し", Now(found, "c.dll", "Last.Go"), found);
        var named = First(il => { il.Emit(OpCodes.Ldnull); il.Emit(OpCodes.Ldstr, "Run"); il.Emit(OpCodes.Callvirt, typeof(Type).GetMethod("GetMethod", new[] { typeof(string) })); il.Emit(OpCodes.Pop); });
        found = CodeInspector.Combine(new[] { File("a.dll", named), Source("b.cs", script) });
        Check("DLLから、文字列で名前を渡したスクリプト", Now(found, "b.cs", "Helper.Go"), found);
        found = CodeInspector.Combine(new[] { File("a.dll", First(il => il.Emit(OpCodes.Call, load.MakeGenericMethod(data)))), File("b.dll", second) });
        Check("DLLが読み込むアセットの型", Now(found, "b.dll", "Data.OnEnable") && !Now(found, "b.dll", "Tool.Run"), found);
        found = CodeInspector.Combine(new[] { File("a.dll", First(il => il.Emit(OpCodes.Call, loadMain))), File("b.dll", second), Source("c.cs", "using System.Diagnostics; using UnityEngine; class Own : ScriptableObject { void OnValidate() { Process.Start(x); } }") });
        Check("DLLが型を絞らずに読み込むアセット", Now(found, "b.dll", "Data.OnEnable") && Now(found, "c.cs", "Own.OnValidate"), found);
        found = CodeInspector.Combine(new[] { File("b.dll", Second("System.Fake")) });
        Check("標準のDLLを名乗るものは、呼び出し元が分からなくても強調する", found.Any(f => f.Where == "Tool.Run" && f.Attention), found);
    }

    // コンパイラと同じ所で行と分岐を区切ること
    static void Lines()
    {
        bool Starts(List<CodeFinding> found) => found.Any(f => f.Hit.what == "Process.Start");
        foreach (var c in "\r\u0085\u2028\u2029")
        {
            var found = CodeInspector.Combine(new[] { Source("a.cs", OnLoad("// a" + c + "Process.Start(x);")) });
            Check($"行コメントを終わらせる文字 U+{(int)c:X4}", Starts(found), found);
            found = CodeInspector.Combine(new[] { Source("a.cs", OnLoad("\n#region a" + c + "Process.Start(x);\n#endregion\n")) });
            Check($"指示の行を終わらせる文字 U+{(int)c:X4}", Starts(found), found);
        }
        foreach (var (code, compiled) in new[]
                 {
                     ("#if false\nX\n#endif", false), ("#if !true\nX\n#endif", false), ("#if (false) // a\nX\n#endif", false), ("#if true\n#else\nX\n#endif", false), ("#if true\n#elif A\nX\n#endif", false),
                     ("#if false\n#if A\n#else\n#endif\nX\n#endif", false), ("#if false\n#else\nX\n#endif", true), ("#if false\n#elif A\nX\n#endif", true), ("#if false\n\"\n/*\n#endif\nX", true), ("#if false\nif (a) {\n#endif\nX", true),
                     ("#if A\nX\n#endif", true), ("#if false || A\nX\n#endif", true), ("#if (false) || (true)\nX\n#endif", true), ("#if true\nX\n#else\n#endif", true),
                 })
        {
            var found = CodeInspector.Combine(new[] { Source("a.cs", OnLoad("\n" + code.Replace("X", "Process.Start(x);") + "\n")) });
            Check("#ifの条件: " + code.Replace("\n", " "), Starts(found) == compiled && (!compiled || found.Any(f => f.Attention)), found);
        }
    }

    static void Limits()
    {
        (string, FileReport) Script(string name, string text) => (name, CodeInspector.InspectFile(name, Encoding.UTF8.GetBytes(text), null));
        var start = OnLoad("Process.Start(x);");
        var normal = "using System.Diagnostics; class Normal { void B() { Process.Start(y); } }";
        bool Kept(List<CodeFinding> found, string file) => found.Any(f => f.File == file && f.Hit.what == "Process.Start" && f.Attention);

        var deep = string.Join("\n", Enumerable.Range(0, 2000).Select(i => $"class C{i} : C{i + 1} {{ public virtual void G() {{ {string.Concat(Enumerable.Range(0, 20).Select(k => $"new C{(i * 7 + k) % 2000}();"))} }} }}"));
        var reports = new[] { Script("a.cs", start), Script("b.cs", deep) };
        var found = CodeInspector.Combine(reports);
        Check("呼び出し関係を追い切れなくても、別のファイルの強調を残す", Kept(found, "a.cs") && reports[0].Item2.unread.Any(u => u.Contains("上限")), found);

        foreach (var (name, filler) in new[]
                 {
                     ("字句数", "void M() { " + string.Concat(Enumerable.Repeat("a;", 1000000)) + " }"),
                     ("参照の総量", string.Concat(Enumerable.Range(0, 20).Select(i => $"void M{i}() {{ {string.Concat(Enumerable.Range(0, 5000).Select(k => $"a{i}_{k},"))} }} "))),
                     ("同名変数の型", "void M() { " + string.Concat(Enumerable.Range(0, 600).Select(i => $"T{i} v;")) + " }"),
                     ("入れ子", string.Concat(Enumerable.Repeat("class N {", 200))),
                     ("文字列の埋め込みの入れ子", "string s = " + string.Concat(Enumerable.Repeat("$\"{", 200))),
                     ("定数の展開量", "const string p = \"" + new string('a', 16384) + "\"; string q = " + string.Join("+", Enumerable.Repeat("p", 600)) + ";"),
                 })
        {
            var usings = name == "参照の総量" ? "using System.Diagnostics; " + string.Concat(Enumerable.Range(0, 6).Select(i => $"using static Some{i}; ")) : "using System.Diagnostics;";
            var padded = Script("a.cs", OnLoad("Process.Start(x);", usings) + " class Z { " + filler);
            found = CodeInspector.Combine(new[] { padded, Script("normal.cs", normal) });
            Check($"{name}の上限を超えても、読めた分の検出を残す", Kept(found, "a.cs") && padded.Item2.unread.Count > 0, found);
            Check($"{name}の上限を超えたら、ほかのスクリプトのタイミングも確かとはみなさない", Kept(found, "normal.cs"), found);
        }
        found = CodeInspector.Combine(new[] { Script("big.cs", new string(' ', 4 * 1024 * 1024 + 1)), Script("normal.cs", normal) });
        Check("読まなかったスクリプトがあれば、タイミングの分からない処理を強調する", Kept(found, "normal.cs"), found);
        found = CodeInspector.Combine(new[] { Script("normal.cs", normal) });
        Check("最後まで読めたら、呼び出し元のない処理は強調しない", !Kept(found, "normal.cs"), found);

        var bytes = File.ReadAllBytes(typeof(Program).Assembly.Location);
        foreach (var (name, strings, work) in new[] { ("文字列の総量", 1, AssemblyReader.DefaultWork), ("解析量", AssemblyReader.DefaultStrings, AssemblyReader.DefaultWork / 1000) })
        {
            var report = new FileReport();
            AssemblyReader.Read(bytes, report, work, strings);
            found = CodeInspector.Combine(new[] { ("a.dll", report) });
            Check($"DLL: {name}の上限を超えても、読めた分の検出を残す", found.Any(f => f.Hit.kind == CodeKind.Process && f.Attention) && report.unread.Any(u => u.Contains("上限")) && report.incomplete, found.Take(5).ToList());
        }
        var labelled = CodeInspector.InspectFile("a.dll", bytes.Take(bytes.Length / 2).ToArray(), Encoding.UTF8.GetBytes("labels:\n- RoslynAnalyzer\n"));
        Check("DLLを読み切れなくても、アナライザーのラベルを見る", labelled.members.Any(m => m.hits.Any(h => h.kind == CodeKind.CompilerSettings)), new List<CodeFinding>());

        var slow = new FileReport();
        var hits = new List<CodeHit>();
        IEnumerable<CodeHit> TimedOut() { yield return new CodeHit { what = "途中まで" }; throw new System.Text.RegularExpressions.RegexMatchTimeoutException(); }
        slow.Collect(hits, TimedOut());
        Check("照合の時間切れでは、それまでの検出を残し、結果を保存しない印を付ける", hits.Count == 1 && slow.timedOut && slow.incomplete && slow.unread.Count == 1, new List<CodeFinding>());
    }

    static void Show(string root)
    {
        var extensions = new[] { ".cs", ".dll", ".winmd", ".rsp" };
        var files = File.Exists(root) ? new[] { root } : Directory.GetFiles(root, "*", SearchOption.AllDirectories).Where(f => extensions.Contains(Path.GetExtension(f).ToLowerInvariant())).ToArray();
        var timer = Stopwatch.StartNew();
        var reports = files.AsParallel().AsOrdered().Select(f => (File.Exists(root) ? Path.GetFileName(f) : Path.GetRelativePath(root, f), CodeInspector.InspectFile(f, File.ReadAllBytes(f), File.Exists(f + ".meta") ? File.ReadAllBytes(f + ".meta") : null))).ToList();
        var found = CodeInspector.Combine(reports);
        Console.WriteLine($"■ {Path.GetFileName(root.TrimEnd('/', '\\'))}: {files.Length}ファイル {timer.ElapsedMilliseconds}ms 強調{found.Count(f => f.Attention)}件（{found.Where(f => f.Attention).Select(f => f.File).Distinct().Count()}ファイル） ほか{found.Count(f => !f.Attention)}件");
        foreach (var f in found.Where(f => f.Attention)) Console.WriteLine($"  {f.Hit.kind}: {f.Hit.what} [{CodeInspector.TriggerText(f.Trigger)}] {f.File}:{f.Hit.line} {f.Route ?? f.Where}");
        foreach (var (file, report) in reports) foreach (var u in report.unread) Console.WriteLine($"  読めない: {file}: {u}");
    }
}

class InitializeOnLoadAttribute : Attribute { }

// DLLの解析対象。テストからは実行しない。
static class SampleCalls
{
    public static string Download(System.Net.WebClient client, Uri uri) => client.DownloadString(uri);
    public static void Set(ProcessStartInfo info, string args) => info.Arguments = args;
    public static string Read(ProcessStartInfo info) => info.Arguments;
    public static object Methods(Type type) => type.GetMethods()[0].Invoke(null, null);
    public static object Constructors(Type type) => type.GetConstructors()[0].Invoke(null);
    public static object Create(Type type) => Activator.CreateInstance(type);
    public static object CreateByName(string name) => Activator.CreateInstance("Example", name);
    public static void Dispatch(dynamic value) => value.Run();
    public static void Ordinary()
    {
        typeof(object).GetMembers();
        Activator.CreateInstance(typeof(object));
        Activator.CreateInstance(typeof(List<int>));
        Activator.CreateInstance("Example", "Example.Tool");
        Activator.CreateInstance<object>();
    }
}
