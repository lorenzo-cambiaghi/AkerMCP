#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using AkerMcp.Shared.Abstraction;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.IO;
using Stride.Core.Mathematics;
using Stride.Core.Presentation.Services;
using Stride.Core.Serialization;
using Stride.Engine;

namespace AkerMcp.StrideAdapter
{
    /// <summary>
    /// Imports a server-synthesized WAV into Stride Game Studio as a sound, the audio twin of
    /// <see cref="StrideSpriteImporter"/>:
    ///   1. writes the WAV under the project's Resources/Placeholders folder and creates a sound
    ///      asset (.sdsnd) over it;
    ///   2. when it has a place (scene_path or a position), adds an entity with an
    ///      AudioEmitterComponent holding that sound to the edited scene asset, through the same
    ///      undoable hierarchy graph as `create`.
    ///
    /// An emitter plays only mono sounds, heard from where it is (AttachSound throws on more
    /// channels when the game loads the scene), so a placed sound is spatialized, and one with
    /// no place is not placed: it stays a stereo sound a script plays as is, the way music and
    /// interface sounds are played in Stride. Godot has a non-positional player for that case;
    /// Stride's emitter has none.
    ///
    /// The audio types are found by name, not referenced: stock Stride keeps the sound asset in
    /// Stride.Assets (Stride.Assets.Media.SoundAsset), a Stride that moves audio into its own
    /// assemblies keeps it elsewhere, and the adapter builds against either. Each is looked up
    /// once, by its full name first: scanning Game Studio's assemblies took 3.5 s cold.
    ///
    /// An emitter keeps no volume, loop or play-on-start: Stride sets those on the sound's
    /// controller at run time. The result says so and gives the line a script needs.
    ///
    /// Runs on the WPF editor thread (ImportSound is dispatched there). Any failure throws.
    /// NOTE: the asset and the emitter are built in a check against Game Studio's assemblies;
    /// the import itself has not run in Game Studio.
    /// </summary>
    public class StrideSoundImporter : ISoundImporter
    {
        public SoundImportResult ImportSound(SoundImportRequest req)
        {
            var session = StrideSceneBridge.Session
                ?? throw new InvalidOperationException("No active Stride session.");
            PackageViewModel package = session.CurrentProject
                ?? session.LocalPackages.FirstOrDefault(p => p.Package != null && !p.Package.IsReadOnly)
                ?? throw new InvalidOperationException("No editable package/project in the session.");
            if (req.Wav == null || req.Wav.Length <= 44)
                throw new InvalidOperationException("The sound is empty: no WAV samples to import.");

            bool hasPosition = req.PosX.HasValue || req.PosY.HasValue || req.PosZ.HasValue;
            bool place = !string.IsNullOrWhiteSpace(req.ScenePath) || hasPosition;

            var pkgOsPath = package.Package.FullPath?.ToOSPath();
            var projectDir = !string.IsNullOrEmpty(pkgOsPath) ? Path.GetDirectoryName(pkgOsPath)! : Path.GetTempPath();
            var resDir = Path.Combine(projectDir, "Resources", "Placeholders");

            // The name first, then the file, unique as an asset and on disk (see StrideSpriteImporter).
            var dir = package.AssetMountPoint;
            var name = UniqueName(dir, Sanitize(req.Name), resDir);

            // Everything that can fail is settled before anything is written: no scene open, a wrong scene_path or a
            // Stride without a sound asset must not leave a stray file or asset behind.
            if (place) StrideSceneBridge.RequireSceneEditor();
            Guid? parentId = place ? ResolveParent(session, req.ScenePath) : null;
            var wavPath = Path.Combine(resDir, name + ".wav");
            var asset = CreateSoundAsset(wavPath, spatialized: place, streamFromDisk: SecondsOf(req.Wav) > StreamAboveSeconds);

            Directory.CreateDirectory(resDir);
            File.WriteAllBytes(wavPath, req.Wav);

            var undo = session.ServiceProvider.Get<IUndoRedoService>();
            AssetViewModel avm;
            using (var tx = undo.CreateTransaction())
            {
                avm = package.CreateAsset(dir, new AssetItem(UFile.Combine(dir.Path, name), asset), true, null);
                undo.SetName(tx, $"Create sound {name}");
            }
            try { session.NotifyAssetPropertiesChanged(new[] { avm }); }
            catch (Exception ex) { Diag("NotifyAssetPropertiesChanged failed: " + ex.Message); }
            try { session.ActiveAssetView?.SelectAssets(new[] { avm }); }
            catch (Exception ex) { Diag("SelectAssets failed: " + ex.Message); }

            if (!place)
            {
                return new SoundImportResult
                {
                    AssetPath = avm.Url,
                    Message = $"Imported sound '{avm.Url}' (source {wavPath}), not placed: " + UnplacedNote(avm.Url, req)
                };
            }

            string nodePath;
            try
            {
                var entity = new Entity(name) { CreateEmitter(avm.AssetItem.Id, avm.Url, name) };
                entity.Transform.Position = new Vector3(req.PosX ?? 0f, req.PosY ?? 0f, req.PosZ ?? 0f);
                StrideSceneBridge.AddEntity(entity, parentId, $"Place sound {name}");
                nodePath = new StrideSceneNode(entity).Path;
            }
            catch (Exception ex)
            {
                // The asset exists: say so, so a retry places it instead of importing a duplicate.
                throw new InvalidOperationException(
                    $"Imported sound '{avm.Url}', but placing it in the scene failed: {ex.Message}", ex);
            }

            return new SoundImportResult
            {
                AssetPath = avm.Url,
                NodePath = nodePath,
                Message = $"Imported sound '{avm.Url}' and placed an AudioEmitterComponent at {nodePath}. " + RuntimeNote(name, req)
            };
        }

        /// <summary>Longer than this, a sound streams from disk when played, as Stride's own music template does.</summary>
        private const double StreamAboveSeconds = 10;

        /// <summary>
        /// The sound asset over a WAV on disk. Internal so a check can build one without an editor session.
        /// Spatialized: compiled mono and heard from where its emitter is, the only way an emitter plays a sound;
        /// otherwise stereo, for a script to play as is. The sample rate stays Stride's 44.1 kHz: ffmpeg resamples the
        /// WAV on compile, and the CELT encoder behind it does not take every rate the server can write (8 to 48 kHz).
        /// </summary>
        internal static AssetWithSource CreateSoundAsset(string wavPath, bool spatialized, bool streamFromDisk)
        {
            var type = SoundAssetType.Value
                ?? throw new InvalidOperationException("This Game Studio has no sound asset type (SoundAsset): is the audio module loaded?");
            var asset = (AssetWithSource)Activator.CreateInstance(type)!;
            asset.Source = new UFile(wavPath);
            SetFlag(asset, "Spatialized", spatialized);
            SetFlag(asset, "StreamFromDisk", streamFromDisk);
            return asset;
        }

        private static void SetFlag(object asset, string name, bool value)
        {
            var flag = asset.GetType().GetProperty(name);
            if (flag == null || !flag.CanWrite || flag.PropertyType != typeof(bool))
                throw new InvalidOperationException($"{asset.GetType().FullName} has no writable {name} flag in this Stride.");
            flag.SetValue(asset, value);
        }

        // Mono 16-bit PCM after a 44-byte header, as the server writes it.
        private static double SecondsOf(byte[] wav)
        {
            int rate = BitConverter.ToInt32(wav, 24);
            return rate > 0 ? (wav.Length - 44) / 2.0 / rate : 0;
        }

        /// <summary>
        /// An AudioEmitterComponent holding a reference to the sound asset under <paramref name="key"/>: the id and url
        /// the editor puts in the emitter's list when a sound is dropped on it, resolved when the scene is compiled.
        /// </summary>
        internal static EntityComponent CreateEmitter(AssetId soundId, string soundUrl, string key)
        {
            var emitterType = EmitterType.Value
                ?? throw new InvalidOperationException("This Game Studio has no AudioEmitterComponent.");
            var field = emitterType.GetField("Sounds");
            var property = field == null ? emitterType.GetProperty("Sounds") : null;
            var listType = field?.FieldType ?? property?.PropertyType
                ?? throw new InvalidOperationException("AudioEmitterComponent has no Sounds list in this Stride.");
            // The sound type from the list itself, so it is found even before anything else has loaded its assembly.
            var soundType = listType.IsGenericType ? listType.GetGenericArguments().Last() : null;
            if (soundType?.FullName != "Stride.Audio.Sound")
                throw new InvalidOperationException($"AudioEmitterComponent.Sounds holds {soundType?.FullName ?? listType.FullName}, not Stride.Audio.Sound.");

            var emitter = (EntityComponent)Activator.CreateInstance(emitterType)!;
            var sounds = (field != null ? field.GetValue(emitter) : property!.GetValue(emitter)) as IDictionary
                ?? throw new InvalidOperationException("AudioEmitterComponent.Sounds is not a dictionary in this Stride.");
            sounds[key] = AttachedReferenceManager.CreateProxyObject(soundType, soundId, soundUrl);
            return emitter;
        }

        // Stride keeps volume, looping and playing on the sound's controller, which exists only while the game runs,
        // and an emitter is heard through an AudioListenerComponent (usually on the camera).
        private static string RuntimeNote(string name, SoundImportRequest req)
        {
            var line = $"var c = Entity.Get<AudioEmitterComponent>()[\"{name}\"]; " + Settings("c", req);
            return "It is heard from the entity's position (an emitter plays mono). Stride sets volume, looping and playing " +
                   $"at run time, so a script on the entity does it in Start(): {line} (an AudioListenerComponent, usually on " +
                   "the camera, hears it).";
        }

        // Not placed: the sound stays stereo and non-positional, which is how Stride plays music and interface sounds.
        private static string UnplacedNote(string url, SoundImportRequest req) =>
            "a script plays it as it is, without an emitter: " +
            $"var s = Content.Load<Sound>(\"{url}\").CreateInstance(); " + Settings("s", req) +
            " Pass scene_path or position to place it on an entity instead, heard from there (mono).";

        private static string Settings(string v, SoundImportRequest req)
        {
            var settings = new List<string>();
            if (req.Loop) settings.Add($"{v}.IsLooping = true;");
            if (Math.Abs(req.Volume - 1f) > 0.001f)
                settings.Add($"{v}.Volume = {req.Volume.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}f;");
            settings.Add($"{v}.Play();");
            return string.Join(" ", settings);
        }

        private static Guid? ResolveParent(SessionViewModel session, string? scenePath)
        {
            var parentPath = scenePath?.Trim();
            if (string.IsNullOrEmpty(parentPath) || parentPath.Trim('/').Length == 0) return null;
            var parent = new StrideSceneGraph(session).GetNode(parentPath)?.UnderlyingObject as Entity
                ?? throw new InvalidOperationException($"Parent '{parentPath}' not found in the open scene.");
            return parent.Id;
        }

        // Stock Stride first (Stride.Assets, Stride.Engine), then a Stride whose audio module has assemblies of its own;
        // a scan of everything loaded only if neither names it. Once per editor session.
        private static readonly Lazy<Type?> SoundAssetType = new Lazy<Type?>(() =>
            Type.GetType("Stride.Assets.Media.SoundAsset, Stride.Assets")
            ?? Type.GetType("Stride.Audio.Assets.SoundAsset, Stride.Audio.Assets")
            ?? FindType(t => t.Name == "SoundAsset" && typeof(AssetWithSource).IsAssignableFrom(t)));

        private static readonly Lazy<Type?> EmitterType = new Lazy<Type?>(() =>
            typeof(Entity).Assembly.GetType("Stride.Engine.AudioEmitterComponent")
            ?? Type.GetType("Stride.Engine.AudioEmitterComponent, Stride.Audio")
            ?? FindType(t => t.FullName == "Stride.Engine.AudioEmitterComponent"));

        private static Type? FindType(Func<Type, bool> match)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.IsDynamic) continue;
                Type[] types;
                try { types = assembly.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray()!; }
                catch { continue; }
                var found = types.FirstOrDefault(t => t.IsClass && !t.IsAbstract && match(t));
                if (found != null) return found;
            }
            return null;
        }

        private static string UniqueName(DirectoryBaseViewModel dir, string baseName, string resDir)
        {
            var existing = new HashSet<string>(dir.Assets.Select(a => a.Name), StringComparer.OrdinalIgnoreCase);
            bool Taken(string n) => existing.Contains(n) || File.Exists(Path.Combine(resDir, n + ".wav"));

            if (!Taken(baseName)) return baseName;
            for (int i = 1; ; i++)
            {
                var n = baseName + "_" + i;
                if (!Taken(n)) return n;
            }
        }

        private static string Sanitize(string name)
        {
            foreach (var c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return string.IsNullOrWhiteSpace(name) ? "sound" : name;
        }

        private static void Diag(string msg) => StrideDiag.Log("sound-importer", msg);
    }
}
