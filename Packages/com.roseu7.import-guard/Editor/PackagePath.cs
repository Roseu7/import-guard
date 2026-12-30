using System;
using System.IO;

namespace Roseu7.ImportGuard
{
    internal static class PackagePath
    {
        // Windowsのストリーム指定を許さない。Trimで消える制御文字も元の表記で判定する。
        static bool InvalidCharacters(string path)
        {
            foreach (var c in path)
                if (c == ':' || char.IsControl(c)) return true;
            return false;
        }

        static bool IsMeta(string path) => path.TrimEnd('.', ' ').EndsWith(".meta", StringComparison.OrdinalIgnoreCase);

        /// <summary>プロジェクト内の相対パスだけを / 区切りにそろえ、不正な場合はnullを返す。</summary>
        public static string Normalize(string root, string pathname)
        {
            if (string.IsNullOrWhiteSpace(pathname) || InvalidCharacters(pathname)) return null;
            pathname = pathname.Trim();
            // 本体の書き込み先が.metaの項目だけを除外する。通常の付随ファイルasset.metaは残す。
            if (Path.IsPathRooted(pathname) || IsMeta(pathname)) return null;
            var full = Path.GetFullPath(Path.Combine(root, pathname));
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
            var relative = Path.GetRelativePath(root, full).Replace('\\', '/');
            return IsMeta(relative) ? null : relative;
        }

        public static string RejectionText(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "書き込み先が空のため除外しました。";
            if (InvalidCharacters(path)) return "書き込み先にコロンまたは制御文字が含まれるため除外しました。";
            if (IsMeta(path.Trim())) return $"書き込み先が.metaのため除外しました: {path}";
            return $"プロジェクト内の相対パスではないため除外しました: {path}";
        }
    }
}
