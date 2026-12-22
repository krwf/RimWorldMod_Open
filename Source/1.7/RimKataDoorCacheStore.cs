using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Xml;

namespace KRWF.RimKata
{
    internal sealed class RimKataDoorCacheRecord
    {
        internal readonly string Key;
        internal readonly string MetadataXml;
        internal readonly string RenderXml;
        internal bool Persisted;
        internal RimKataBreachDoorSnapshot Snapshot;

        internal RimKataDoorCacheRecord(string key, string metadata, string render)
        {
            Key = key;
            MetadataXml = metadata;
            RenderXml = render;
        }
    }

    internal sealed class RimKataDoorCacheStore
    {
        internal const int SchemaVersion = 1;
        private readonly string directory;
        private readonly Dictionary<string, RimKataDoorCacheRecord> prepared =
            new Dictionary<string, RimKataDoorCacheRecord>(StringComparer.Ordinal);
        private readonly Queue<RimKataDoorCacheRecord> pending = new Queue<RimKataDoorCacheRecord>();
        private string manifest;
        private Batch batch;
        private bool disabled;
        // A previous game's last batch may still be finishing. Do not prune its
        // directory or start another writer until it releases the path.
        private static string writingDirectory;
        internal static bool IsWritingTo(string path) =>
            string.Equals(Volatile.Read(ref writingDirectory), path, StringComparison.OrdinalIgnoreCase);
        internal bool HasWork => batch != null || pending.Count != 0;

        // A disk cache is optional; savegame snapshots still contain their complete recipe.
        internal RimKataDoorCacheStore() { }

        internal RimKataDoorCacheStore(string modRoot, string gameId, string environmentKey, string environment)
        {
            if (!Guid.TryParseExact(gameId, "N", out Guid parsedId))
                throw new ArgumentException("Invalid door cache game ID.", nameof(gameId));
            directory = Path.GetFullPath(Path.Combine(modRoot, "door", parsedId.ToString("N"), environmentKey));
            manifest = environment;
        }

        internal static string EnvironmentKey(XmlDocument environment, out string xml)
        {
            Validate(environment, "RimKataDoorEnvironment");
            string content = environment.DocumentElement.OuterXml;
            string key = Fingerprint(content, string.Empty);
            xml = content;
            return key;
        }

        internal RimKataDoorCacheRecord Prepare(XmlDocument metadata, XmlDocument render)
        {
            Validate(metadata, "RimKataDoorMetadata");
            Validate(render, "RimKataDoorRender");
            string first = metadata.DocumentElement.OuterXml;
            string second = render.DocumentElement.OuterXml;
            string key = Fingerprint(first, second);
            if (prepared.TryGetValue(key, out RimKataDoorCacheRecord ready)) return ready;
            ready = new RimKataDoorCacheRecord(key, first, second);
            prepared.Add(key, ready);
            // Exactly one reference per distinct recipe, never per spawned door.
            if (directory != null && !disabled) pending.Enqueue(ready);
            return ready;
        }

        // Runs on the owning game's main thread. Never wait for disk or pass a
        // record (which also owns live snapshots and materials) to the worker.
        internal void Pump(Action<string, Exception> warn)
        {
            if (batch != null)
            {
                if (!batch.Done) return;
                Batch completed = batch;
                batch = null;
                if (completed.Failure != null)
                {
                    disabled = true;
                    pending.Clear();
                    warn("directory", completed.Failure);
                    return;
                }
                foreach (Pair pair in completed.Pairs)
                {
                    if (pair.Failure == null) prepared[pair.Key].Persisted = true;
                    else warn("save:" + pair.Key, pair.Failure);
                }
            }
            if (pending.Count == 0 || Volatile.Read(ref writingDirectory) != null) return;
            var next = new Batch(directory, manifest, Math.Min(pending.Count, 16));
            if (Interlocked.CompareExchange(ref writingDirectory, directory, null) != null) return;
            try
            {
                for (int i = 0; i < next.Pairs.Length; i++) next.Pairs[i] = new Pair(pending.Dequeue());
                if (!ThreadPool.QueueUserWorkItem(next.Save))
                    throw new InvalidOperationException("Unable to schedule door cache storage.");
                batch = next;
                manifest = null;
            }
            catch (Exception exception)
            {
                Volatile.Write(ref writingDirectory, null);
                disabled = true;
                pending.Clear();
                warn("schedule", exception);
            }
        }

        private struct Pair
        {
            internal readonly string Key, Metadata, Render;
            internal Exception Failure;

            internal Pair(RimKataDoorCacheRecord record)
            {
                Key = record.Key;
                Metadata = record.MetadataXml;
                Render = record.RenderXml;
                Failure = null;
            }
        }

        private sealed class Batch
        {
            private readonly string path, environment;
            internal readonly Pair[] Pairs;
            internal Exception Failure;
            internal volatile bool Done;

            internal Batch(string directory, string manifest, int count)
            {
                path = directory;
                environment = manifest;
                Pairs = new Pair[count];
            }

            internal void Save(object unused)
            {
                try
                {
                    if (environment != null)
                    {
                        Directory.CreateDirectory(path);
                        WriteAtomic(Path.Combine(path, "environment.xml"), environment);
                    }
                    for (int i = 0; i < Pairs.Length; i++)
                    {
                        try
                        {
                            Pair pair = Pairs[i];
                            string file = Path.Combine(path, pair.Key);
                            if (TryRead(file, pair)) continue;
                            WriteAtomic(file + ".render.xml", pair.Render);
                            WriteAtomic(file + ".xml", pair.Metadata);
                        }
                        catch (Exception exception) { Pairs[i].Failure = exception; }
                    }
                }
                catch (Exception exception) { Failure = exception; }
                finally
                {
                    Volatile.Write(ref writingDirectory, null);
                    Done = true;
                }
            }
        }

        private static bool TryRead(string file, Pair pair)
        {
            try
            {
                if (!File.Exists(file + ".xml") || !File.Exists(file + ".render.xml")) return false;
                XmlDocument metadata = Read(file + ".xml");
                XmlDocument render = Read(file + ".render.xml");
                Validate(metadata, "RimKataDoorMetadata");
                Validate(render, "RimKataDoorRender");
                return metadata.DocumentElement.OuterXml == pair.Metadata
                    && render.DocumentElement.OuterXml == pair.Render;
            }
            catch (IOException) { return false; }
            catch (InvalidDataException) { return false; }
            catch (XmlException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        internal static XmlDocument Document(string root)
        {
            var document = new XmlDocument { XmlResolver = null };
            XmlElement element = document.CreateElement(root);
            element.SetAttribute("schemaVersion", SchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
            document.AppendChild(element);
            return document;
        }

        private static void Validate(XmlDocument document, string root)
        {
            if (document?.DocumentElement?.Name != root
                || document.DocumentElement.GetAttribute("schemaVersion")
                    != SchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture))
                throw new InvalidDataException("Unsupported RimKata door cache document.");
        }

        private static XmlDocument Read(string path)
        {
            var document = new XmlDocument { XmlResolver = null };
            using (XmlReader reader = XmlReader.Create(path, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreWhitespace = true,
                MaxCharactersInDocument = 1024 * 1024
            })) document.Load(reader);
            return document;
        }

        private static string Fingerprint(string metadata, string render)
        {
            using (SHA256 hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(metadata + "\n" + render)))
                    .Replace("-", string.Empty).ToLowerInvariant();
        }

        private static void WriteAtomic(string destination, string xml)
        {
            // Appending to the full SHA filename can exceed the Windows/Mono path limit; atomic replacement also requires the same volume.
            string temporary = Path.Combine(Path.GetDirectoryName(destination),
                Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                var document = new XmlDocument { XmlResolver = null };
                document.LoadXml(xml);
                using (XmlWriter writer = XmlWriter.Create(temporary, new XmlWriterSettings
                {
                    Encoding = new UTF8Encoding(false), Indent = true
                })) document.Save(writer);
                if (File.Exists(destination)) File.Replace(temporary, destination, null);
                else File.Move(temporary, destination);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }
}
