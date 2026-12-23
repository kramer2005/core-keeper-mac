// Where the port keeps its saves. Unity names the folder after the bundle identifier
// (~/Library/Application Support/local.corekeeper.macport); managed-patch points every
// Application.persistentDataPath call here instead, at the layout the game uses on Windows:
// ~/Library/Application Support/Pugstorm/Core Keeper/Steam/<steam id>/.
using System;
using System.IO;
using UnityEngine;

namespace MacPort
{
    public static class Paths
    {
        private static readonly object s_lock = new object();
        private static string s_path;

        public static string PersistentDataPath()
        {
            lock (s_lock)
            {
                if (s_path != null) return s_path;
                string support = Path.Combine(Environment.GetEnvironmentVariable("HOME"), "Library/Application Support");
                s_path = Choose(Path.Combine(support, Application.identifier), Path.Combine(support, "Pugstorm/Core Keeper"),
                    message => Debug.Log("MacPort saves: " + message));
                return s_path;
            }
        }

        // Returns the folder to use, first copying saves made by an earlier build. The game's cloud sync deletes cloud
        // files that are missing locally, so it must never start on an empty folder while saves exist in the old one:
        // if the copy fails, the old folder stays in use. The old folder is left as it was, as a backup.
        public static string Choose(string oldDir, string newDir, Action<string> log)
        {
            string saves = Path.Combine(newDir, "Steam"), oldSaves = Path.Combine(oldDir, "Steam");
            try
            {
                Directory.CreateDirectory(newDir);
                if (Directory.Exists(saves) || !Directory.Exists(oldSaves)) return newDir;
                string partial = saves + ".migrating";
                if (Directory.Exists(partial)) Directory.Delete(partial, true); // left by an interrupted copy
                Copy(oldSaves, partial);
                foreach (string entry in Directory.GetFileSystemEntries(oldDir))
                {
                    string name = Path.GetFileName(entry), target = Path.Combine(newDir, name);
                    if (name == "Steam" || File.Exists(target) || Directory.Exists(target)) continue;
                    if (Directory.Exists(entry)) Copy(entry, target); else CopyFile(entry, target);
                }
                Directory.Move(partial, saves); // last: the saves appear all at once or not at all
                log("copied from " + oldDir + " to " + newDir + " (the old folder is kept)");
                return newDir;
            }
            catch (Exception e)
            {
                log("could not copy saves to " + newDir + ", still using " + oldDir + ": " + e.Message);
                return oldDir;
            }
        }

        private static void Copy(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (string file in Directory.GetFiles(from)) CopyFile(file, Path.Combine(to, Path.GetFileName(file)));
            foreach (string dir in Directory.GetDirectories(from)) Copy(dir, Path.Combine(to, Path.GetFileName(dir)));
        }

        private static void CopyFile(string from, string to)
        {
            File.Copy(from, to, true);
            File.SetLastWriteTimeUtc(to, File.GetLastWriteTimeUtc(from)); // cloud sync compares file times
        }
    }
}
