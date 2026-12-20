using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using BackstagePass.Library;
using SongNode = RebirthClient.Common.Song.SongNode;

namespace BackstagePass.Game;

/// <summary>
/// Cover art for custom songs. The game's covers come from <c>SongNode.AlbumArt</c>: every cover consumer
/// (music library, tour song selection, next-track view) awaits <c>SongEntryExtensions.LoadAlbumArt</c>, which
/// returns <c>SongManager.GetSongNode(id).AlbumArt</c> (and throws when there is no node; a null texture means
/// "keep the default cover"). That loader is an async UniTask, so instead of hooking it we answer
/// GetSongNode for custom ids with a stand-in node (no package data, finalizer suppressed) whose AlbumArt is
/// the song's album.png / album.jpg, decoded on the main thread and downscaled to <see cref="MaxSize"/>.
/// </summary>
internal static class AlbumArt
{
    public static bool Enabled = true;
    const int MaxSize = 512, CacheSize = 48;
    const long MaxFileBytes = 16 << 20;

    static int _mainThread = -1;
    [ThreadStatic] static bool _listItemInit;
    static bool _nodeFailed, _decodeFailedLogged, _offThreadLogged;

    static readonly Dictionary<string, SongNode> Nodes = new();
    static readonly Dictionary<string, Texture2D> Textures = new();
    static readonly LinkedList<string> Lru = new();
    static readonly HashSet<string> Failed = new();
    static readonly ConcurrentDictionary<string, Task<byte[]>> Bytes = new();

    public static void Init() => _mainThread = Environment.CurrentManagedThreadId;

    /// <summary>Song-list rows ask for the node only to keep it: prefetch the file instead of decoding it.</summary>
    public static void ListItemInitPrefix(RebirthCommon.Song.SongEntry entry)
    {
        _listItemInit = true;
        try { if (Enabled && entry != null && CustomSongs.Get(entry.Id) is CustomSong s) Prefetch(s); } catch { }
    }

    public static void ListItemInitPostfix() => _listItemInit = false;

    /// <summary>The stand-in node for a custom song (null when it cannot be made: callers then see "no node").</summary>
    public static SongNode NodeFor(CustomSong song)
    {
        if (_nodeFailed) return null;
        try
        {
            SongNode node;
            lock (Nodes)
            if (!Nodes.TryGetValue(song.Id, out node))
            {
                var ptr = IL2CPP.il2cpp_object_new(Il2CppClassPointerStore<SongNode>.NativeClassPtr);
                node = new SongNode(ptr);
                // Its finalizer would close a package file handle this node never had.
                Il2CppSystem.GC.SuppressFinalize(node);
                node._Id_k__BackingField = song.Id;
                Nodes[song.Id] = node;   // kept alive (and reused) for the session
            }
            if (Enabled && !_listItemInit)
            {
                if (Environment.CurrentManagedThreadId == _mainThread) node.AlbumArt = TextureFor(song);
                else if (!_offThreadLogged) { _offThreadLogged = true; Plugin.L.LogInfo("Album art: cover requested off the main thread; not decoded there"); }
            }
            return node;
        }
        catch (Exception e)
        {
            _nodeFailed = true;
            Plugin.L.LogWarning("Album art disabled (stand-in song node failed): " + e.Message);
            return null;
        }
    }

    static void Prefetch(CustomSong s)
    {
        if (s.AlbumArt == null || Textures.ContainsKey(s.Id) || Failed.Contains(s.Id)) return;
        Bytes.GetOrAdd(s.Id, _ => Task.Run(() =>
        {
            var fi = new FileInfo(s.AlbumArt);
            return fi.Length > MaxFileBytes ? null : File.ReadAllBytes(s.AlbumArt);
        }));
    }

    static Texture2D TextureFor(CustomSong s)
    {
        if (s.AlbumArt == null || Failed.Contains(s.Id)) return null;
        if (Textures.TryGetValue(s.Id, out var cached) && cached != null)
        {
            Lru.Remove(s.Id); Lru.AddFirst(s.Id);
            return cached;
        }
        try
        {
            Prefetch(s);
            var task = Bytes[s.Id];
            if (!task.Wait(500)) return null;          // still reading (cloud file?): default cover this time
            Bytes.TryRemove(s.Id, out _);
            var data = task.Result ?? throw new InvalidDataException("file too large");
            var tex = Decode(data) ?? throw new InvalidDataException("not a PNG/JPEG Unity can read");
            tex.name = "BackstagePass cover " + s.Id;
            tex.hideFlags = HideFlags.DontUnloadUnusedAsset;
            Textures[s.Id] = tex; Lru.AddFirst(s.Id);
            while (Lru.Count > CacheSize)
            {
                var old = Lru.Last.Value; Lru.RemoveLast();
                if (Textures.Remove(old, out var t) && t != null) UnityEngine.Object.Destroy(t);
                SongNode n; lock (Nodes) Nodes.TryGetValue(old, out n);
                if (n != null) n.AlbumArt = null;
            }
            return tex;
        }
        catch (Exception e)
        {
            Failed.Add(s.Id);
            Bytes.TryRemove(s.Id, out _);
            if (!_decodeFailedLogged) Plugin.L.LogWarning($"[{s.Name}] album art not shown: {(e as AggregateException)?.InnerException?.Message ?? e.Message} (further failures are not logged)");
            _decodeFailedLogged = true;
            return null;
        }
    }

    static Texture2D Decode(byte[] data)
    {
        var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true);   // mips: smooth Blit downscale, smooth small covers
        if (!ImageConversion.LoadImage(tex, (Il2CppStructArray<byte>)data, false)) { UnityEngine.Object.Destroy(tex); return null; }
        int w = tex.width, h = tex.height;
        if (w <= MaxSize && h <= MaxSize) { tex.Apply(false, true); return tex; }

        double f = (double)MaxSize / Math.Max(w, h);
        int nw = Math.Max(1, (int)Math.Round(w * f)), nh = Math.Max(1, (int)Math.Round(h * f));
        var rt = RenderTexture.GetTemporary(nw, nh, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
        var prev = RenderTexture.active;
        try
        {
            rt.filterMode = FilterMode.Bilinear;
            Graphics.Blit(tex, rt);
            RenderTexture.active = rt;
            var small = new Texture2D(nw, nh, TextureFormat.RGBA32, false);
            small.ReadPixels(new Rect(0, 0, nw, nh), 0, 0, false);
            small.Apply(false, true);
            UnityEngine.Object.Destroy(tex);
            return small;
        }
        catch
        {
            tex.Apply(false, true);   // downscale failed: full size is still a valid cover
            return tex;
        }
        finally
        {
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(rt);
        }
    }
}
