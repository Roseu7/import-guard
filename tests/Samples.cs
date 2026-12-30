using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Win32;

// 読ませるための見本。テストからは呼ばないので、どれも実行されない
[InitializeOnLoad]
static class SampleLoad
{
    static SampleLoad()
    {
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(SampleSettings).TypeHandle);
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(SampleGenericSettings<int>).TypeHandle);
        _ = System.Text.Json.JsonSerializer.Deserialize<SampleJsonPalette<List<SampleShade>>>("{}");
        var xml = new System.Xml.Serialization.XmlSerializer(typeof(SampleXmlPalette));
        _ = new System.Xml.Serialization.XmlSerializer(typeof(SampleShade));
        _ = xml.Deserialize(TextReader.Null);
        SampleCalled.Go();
        _ = new SampleRead()[0];
        new SampleWrite()[0] = 1;
        _ = new SampleNotIndexed();
        Action later = () => new WebClient();
        later();
        foreach (var _ in SampleCalled.Iterate()) { }
        SampleCalled.Wait().Wait();
        ISample sample = new SampleImplementation();
        sample.Act();
        IRender<int> renderer = new SampleRenderer();
        renderer.Render();
        SampleBase<int> view = new SampleView();
        view.Draw();
        using (new SampleDisposed()) { }
        using (new SampleExplicitlyDisposed()) { }
        Console.WriteLine("" + new SamplePrinted() + new SampleFinalized());
        Console.WriteLine(string.Concat("https://disc", sample.ToString(), "ord.com/api/", "webhooks/1"));
    }
}

class SampleGenericSettings<T> { static SampleGenericSettings() { _ = Environment.MachineName; } }
class SampleJsonPalette<T> { static SampleJsonPalette() { _ = Environment.MachineName; } }
public class SampleXmlPalette { static SampleXmlPalette() { _ = Environment.MachineName; } }
public class SampleShade { static SampleShade() { _ = Environment.UserName; } }

static class SampleSettings
{
    static SampleSettings() => Console.WriteLine(Environment.MachineName);
}

class SampleRead
{
    public int this[int i] { get { Console.WriteLine(Environment.UserName); return i; } set { Console.WriteLine(Environment.MachineName); } }
}
class SampleWrite
{
    public int this[int i] { get { Console.WriteLine(Environment.MachineName); return i; } set { Console.WriteLine(Environment.UserName); } }
}
class SampleNotIndexed
{
    public string this[int i] => Environment.UserName;
}

static class SampleCalled
{
    public static void Go() => Process.Start("sample");

    public static IEnumerable<int> Iterate()
    {
        yield return 1;
        Registry.CurrentUser.OpenSubKey("sample");
    }

    public static async Task Wait()
    {
        await Task.Yield();
        Console.WriteLine("sample/User Data/Default");
    }
}

interface ISample { void Act(); }

class SampleOther { public virtual void Act() => Process.Start("other"); }
class SampleInherited { public void Act() => Process.Start("inherited"); }
class SampleViaBase : SampleInherited, ISample { }
class SampleOverload : ISample
{
    public void Act() { }
    public virtual void Act(int value) => Process.Start("overload");
}
class SampleExplicitGeneric : IRender<int> { void IRender<int>.Render() => Process.Start("generic"); }
class SampleExplicit : ISample { void ISample.Act() => Process.Start("explicit"); }
interface IRender<T> { void Render(); }
class SampleRenderer : IRender<int> { public void Render() => Process.Start("render"); }
class SampleBase<T> { public virtual void Draw() { } }
class SampleView : SampleBase<int> { public override void Draw() => Process.Start("view"); }
class SampleHidden : SampleBase<int> { public new virtual void Draw() => Process.Start("hidden"); }

class SampleImplementation : ISample
{
    public void Act() => File.Delete("sample");
}

class SampleDisposed : IDisposable
{
    public void Dispose() => Process.Start("sample");
}

class SampleExplicitlyDisposed : IDisposable
{
    void IDisposable.Dispose() => Process.Start("sample");
}

class SamplePrinted
{
    public override string ToString()
    {
        Process.Start("sample");
        return "";
    }
}

class SampleFinalized
{
    ~SampleFinalized() => Process.Start("sample");
}

static class SampleStream
{
    public static void Write() => new FileStream("Assets/X.cs", FileMode.Create).Close();
    public static void Read() => new FileStream("Assets/X.cs", FileMode.Open, FileAccess.Read).Close();
}

static class SampleUnused
{
    public static void Go(byte[] data)
    {
        Assembly.Load(data);
        Assembly.Load("System");
        Console.WriteLine(Environment.GetFolderPath(Environment.SpecialFolder.Startup));
    }
}

// スクリプトから呼ばれるDLLの代わり
static class LinkTool
{
    public static void Run() => Hidden();
    static void Hidden() => Process.Start("link.txt");
    public static int Value { get { Process.Start("link.txt"); return 1; } }
    public static void Nothing() { }
}
class LinkMade { public LinkMade() { Process.Start("link.txt"); } }
class LinkBase { public void Inherited() { Process.Start("link.txt"); } }
class LinkDerived : LinkBase { }
interface ILink { void Through(); }
class LinkImplementation : ILink { public void Through() { Process.Start("link.txt"); } }
static class LinkExtensions { public static void LinkExtend(this string s) { Process.Start(s); } }
class LinkSingle { public static readonly LinkSingle Instance = new LinkSingle(); public void Single() { Process.Start("link.txt"); } }
[InitializeOnLoad]
static class LinkNamed
{
    static LinkNamed() { typeof(LinkNamed).GetMethod("Target").Invoke(null, null); }
    public static void Target() { Process.Start("link.txt"); }
}
