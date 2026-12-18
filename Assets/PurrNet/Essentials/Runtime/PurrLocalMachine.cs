#if UNITY_EDITOR
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
#endif

namespace PurrNet.Utils
{
    /// <summary>
    /// What tells this developer's machine from every other for PurrTransport's Local Discovery:
    /// a tag made from a random value kept in the user's own files, outside any project, so it is
    /// never committed and two people on one project never share it. The editor reads it here; a
    /// build carries the tag of the machine that built it as an application constant.
    /// </summary>
    internal static class PurrLocalMachine
    {
        /// <summary>The application constant holding the tag of the machine that made a build.</summary>
        public const string ConstantKey = "PurrNet.LocalDiscovery";

#if UNITY_EDITOR
        static string _tag;

        /// <summary>
        /// This machine's tag, 32 lowercase hex characters; the same for every editor and compile
        /// of this user. Null when the user's folder can't be read or written.
        /// </summary>
        public static string Tag()
        {
            if (_tag != null)
                return _tag;

            try
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrEmpty(home))
                    return null;

                var folder = Path.Combine(home, ".purrnet");
                var path = Path.Combine(folder, "local-discovery");
                var secret = Read(path);

                if (secret == null)
                {
                    // Another editor or compile may be writing it at this moment: whoever moves
                    // its file into place first wins, and everyone reads that one.
                    Directory.CreateDirectory(folder);
                    var bytes = new byte[32];
                    using (var random = RandomNumberGenerator.Create())
                        random.GetBytes(bytes);
                    var mine = path + "." + Guid.NewGuid().ToString("N");
                    File.WriteAllText(mine, Hex(bytes, bytes.Length));
                    try
                    {
                        File.Move(mine, path);
                    }
                    catch (IOException)
                    {
                        File.Delete(mine);
                    }

                    secret = Read(path);
                    if (secret == null)
                        return null;
                }

                using var sha = SHA256.Create();
                _tag = Hex(sha.ComputeHash(Encoding.UTF8.GetBytes("PurrNet Local Discovery\n" + secret)), 16);
                return _tag;
            }
            catch
            {
                return null;
            }
        }

        static string Read(string path)
        {
            if (!File.Exists(path))
                return null;

            var text = File.ReadAllText(path).Trim();
            bool valid = text.Length == 64;
            for (var i = 0; valid && i < text.Length; i++)
                valid = text[i] >= '0' && text[i] <= '9' || text[i] >= 'a' && text[i] <= 'f';

            if (valid)
                return text;

            // Not ours, or cut short by a crash: replace it.
            File.Delete(path);
            return null;
        }

        static string Hex(byte[] bytes, int count)
        {
            var text = new StringBuilder(count * 2);
            for (var i = 0; i < count; i++)
                text.Append(bytes[i].ToString("x2"));
            return text.ToString();
        }
#endif
    }
}
