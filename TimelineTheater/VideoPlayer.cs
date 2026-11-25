using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using LibVLCSharp.Shared;
using TerraFX.Interop.DirectX;

namespace TimelineTheater;

// libvlc decodes into a CPU buffer; the render thread copies the newest frame into a D3D11 texture.
public sealed unsafe class VideoPlayer : IDisposable
{
    // Created on a worker: loading libvlc's plugin DLLs takes seconds under Wine.
    private LibVLC? libVlc;
    private volatile MediaPlayer? player;

    // libvlc holds raw function pointers to these; keep them alive.
    private MediaPlayer.LibVLCVideoFormatCb? formatCb;
    private MediaPlayer.LibVLCVideoCleanupCb? cleanupCb;
    private MediaPlayer.LibVLCVideoLockCb? lockCb;
    private MediaPlayer.LibVLCVideoDisplayCb? displayCb;
    private volatile bool initFailed;

    private readonly object frameLock = new();
    private byte* decodeBuffer;
    private byte* frontBuffer;
    private int frameWidth;
    private int frameHeight;
    // libvlc's converters write whole 32-pixel blocks, so the buffers are padded on both axes.
    private int framePitch;
    private int frameLines;
    private bool frameDirty;

    private IDalamudTextureWrap? texture;

    // Kept for a few frames so nothing still queued on the GPU points at a freed texture.
    private readonly List<(IDalamudTextureWrap Wrap, int FreeAtFrame)> retired = new();
    private int drawFrame;

    // libvlc calls can block for a while and are forbidden on its event threads, so they all run
    // one at a time on this chain, which starts with libvlc's own startup.
    private Task commandChain;
    private readonly object chainLock = new();

    // The game's threads never call libvlc: its locks are held for a long time while switching
    // videos, and a getter called from the game would wait on them. Events copy state here instead.

    private long timeMs;
    private long lengthMs;
    private volatile bool isPlaying;

    // Each Load gets a number; end/error events carry it, so a late "ended" from a skipped video is ignored.
    private volatile int loadSeq;
    private volatile int endedSeq = -1;
    private volatile int errorSeq = -1;
    private volatile string? error;

    // Until the new video draws its first frame, the old picture is hidden.
    private volatile int activeSeq = -1;
    private long timeChangedTick;
    private int stalledEndSeq = -1;
    private volatile int frameSeq = -1;

    // Quick skips are merged so only the video landed on is opened; opening and tearing down a
    // stream per skip is what wedged libvlc.
    private const int LoadSettleMs = 250;
    private readonly object loadLock = new();
    private string? pendingUrl;
    private int pendingSeq;
    private long lastLoadTick;
    private bool loadQueued;
    private Media? currentMedia;

    private volatile string? busyWhat;
    private long busySince;
    private readonly Timer stallTimer;
    private bool stallLogged;

    // Retried until the audio output exists; volume can't be set before then.
    private int wantVolume = -1;
    private bool wantMute;
    private volatile bool audioApplied;
    private volatile bool audioPending;
    private long nextAudioRetry;

    public VideoPlayer()
    {
        var dir = Path.Combine(Plugin.PluginInterface.AssemblyLocation.DirectoryName!, "libvlc", "win-x64");
        initTask = Task.Run(() => Init(dir));
        commandChain = initTask;
        stallTimer = new Timer(_ => CheckStall(), null, 5000, 5000);
    }

    private const int VlcLogLines = 150;
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> vlcLog = new();

    private void DumpVlcLog()
    {
        var lines = vlcLog.ToArray();
        Plugin.Log.Warning($"Last {lines.Length} libvlc messages:\n" + string.Join("\n", lines));
    }

    private void CheckStall()
    {
        var what = busyWhat;
        if (what == null)
        {
            stallLogged = false;
            return;
        }
        var secs = (Environment.TickCount64 - Interlocked.Read(ref busySince)) / 1000;
        if (secs < 5 || stallLogged)
            return;
        stallLogged = true;
        Plugin.Log.Warning($"libvlc has been stuck in {what} for {secs} s; later player commands are waiting on it.");
        DumpVlcLog();
    }

    private readonly Task initTask;

    public bool Broken => initFailed;

    private void Init(string dir)
    {
        try
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            Core.Initialize(dir);

            var vlc = new LibVLC("--no-osd", "--no-video-title-show", "--no-snapshot-preview",
                // Software decoding: frames come back to the CPU anyway, and GPU decoding through Wine is less predictable.
                "--avcodec-hw=none",
                // Not WASAPI: under Wine its clock breaks when the audio runs out, so the end never arrives.
                "--aout=directsound,waveout");

            // Kept in memory and written to the log only when the player jams.
            vlc.Log += (_, e) =>
            {
                vlcLog.Enqueue($"{DateTime.Now:HH:mm:ss.fff} {e.Level} {e.Module}: {e.Message}");
                while (vlcLog.Count > VlcLogLines)
                    vlcLog.TryDequeue(out var _);
            };
            var mp = new MediaPlayer(vlc);

            formatCb = OnFormat;
            cleanupCb = OnCleanup;
            lockCb = OnLock;
            displayCb = OnDisplay;
            mp.SetVideoFormatCallbacks(formatCb, cleanupCb);
            mp.SetVideoCallbacks(lockCb, null, displayCb);

            // libvlc's event thread: only copy values here, never call back into the player.
            mp.TimeChanged += (_, e) =>
            {
                Interlocked.Exchange(ref timeMs, e.Time);
                Interlocked.Exchange(ref timeChangedTick, Environment.TickCount64);
            };
            mp.LengthChanged += (_, e) => Interlocked.Exchange(ref lengthMs, e.Length);
            mp.Playing += (_, _) =>
            {
                isPlaying = true;
                audioApplied = false;  // a new audio output may have just been made
            };
            mp.Paused += (_, _) => isPlaying = false;
            mp.Stopped += (_, _) => isPlaying = false;
            mp.EndReached += (_, _) => isPlaying = false;
            mp.EncounteredError += (_, _) => isPlaying = false;

            libVlc = vlc;
            player = mp;
            Plugin.Log.Info($"Video decoder ready in {started.ElapsedMilliseconds} ms");
        }
        catch (Exception e)
        {
            initFailed = true;
            Plugin.Log.Error(e, "Starting libvlc failed");
        }
    }

    public string? CurrentUrl { get; private set; }

    public bool IsPlaying => isPlaying;
    public bool HasMedia => CurrentUrl != null;
    public long TimeMs => Math.Max(0, Interlocked.Read(ref timeMs));
    public long LengthMs => Math.Max(0, Interlocked.Read(ref lengthMs));
    public (int Width, int Height) FrameSize => (frameWidth, frameHeight);

    public bool ConsumeEndReached()
    {
        // Safety net: libvlc sometimes never says it ended when the clock stalls in the last second.
        var seq = loadSeq;
        var len = LengthMs;
        if (endedSeq < 0 && isPlaying && activeSeq == seq && stalledEndSeq != seq && len > 0
            && TimeMs >= len - 1000
            && Environment.TickCount64 - Interlocked.Read(ref timeChangedTick) > 3000)
        {
            stalledEndSeq = seq;
            Plugin.Log.Info("Video stalled at its end without finishing; moving on.");
            return true;
        }

        var e = endedSeq;
        if (e < 0)
            return false;
        endedSeq = -1;
        return e == loadSeq;
    }

    public string? ConsumeError()
    {
        var s = errorSeq;
        if (s < 0)
            return null;
        errorSeq = -1;
        var e = error;
        error = null;
        return s == loadSeq ? e : null;
    }

    public void Load(string url)
    {
        CurrentUrl = url;
        var seq = Interlocked.Increment(ref loadSeq);
        endedSeq = errorSeq = -1;
        isPlaying = false;
        Interlocked.Exchange(ref timeMs, 0);
        Interlocked.Exchange(ref lengthMs, 0);
        lock (loadLock)
        {
            pendingUrl = url;
            pendingSeq = seq;
            lastLoadTick = Environment.TickCount64;
            if (loadQueued)
                return;
            loadQueued = true;
        }
        Enqueue("opening a video", RunPendingLoad);
    }

    private void RunPendingLoad(MediaPlayer p)
    {
        string url;
        int seq;
        while (true)
        {
            long wait;
            lock (loadLock)
            {
                wait = LoadSettleMs - (Environment.TickCount64 - lastLoadTick);
                if (wait <= 0)
                {
                    url = pendingUrl!;
                    seq = pendingSeq;
                    loadQueued = false;
                    break;
                }
            }
            Thread.Sleep((int)Math.Min(wait, 50));
        }

        if (seq != loadSeq)
            return;

        var media = new Media(libVlc!, new Uri(url));
        media.AddOption(":network-caching=1500");
        media.StateChanged += (_, e) => OnMediaState(seq, e.State);
        p.Play(media);
        activeSeq = seq;

        // The player holds its own reference; ours only kept the events attached.
        var old = currentMedia;
        currentMedia = media;
        old?.Dispose();
    }

    private void OnMediaState(int seq, VLCState state)
    {
        if (state == VLCState.Ended)
            endedSeq = seq;
        else if (state == VLCState.Error)
        {
            error = "The video failed to load.";
            errorSeq = seq;
        }
    }

    public void Stop()
    {
        CurrentUrl = null;
        var seq = Interlocked.Increment(ref loadSeq);
        endedSeq = errorSeq = -1;
        isPlaying = false;
        Interlocked.Exchange(ref timeMs, 0);
        Interlocked.Exchange(ref lengthMs, 0);
        Enqueue("stopping", p =>
        {
            // A Load came after this Stop and already started; leave it playing.
            if (seq != loadSeq)
                return;
            activeSeq = -1;
            p.Stop();
        });
        lock (frameLock)
            frameDirty = false;
    }

    public void TogglePause()
    {
        if (CurrentUrl == null)
            return;
        Enqueue("pausing", p =>
        {
            if (p.State is VLCState.Ended or VLCState.Stopped)
                Restart(p);
            else
                p.SetPause(p.IsPlaying);
        });
    }

    public void Pause() => Enqueue("pausing", p => p.SetPause(true));

    public void Replay()
    {
        stalledEndSeq = -1;
        Interlocked.Exchange(ref timeChangedTick, Environment.TickCount64);
        Enqueue("restarting a video", Restart);
    }

    public void SeekBy(long deltaMs)
    {
        Enqueue("seeking", p =>
        {
            if (p.State is VLCState.Ended or VLCState.Stopped)
                Restart(p);
            var target = Math.Clamp(p.Time + deltaMs, 0, Math.Max(0, p.Length - 250));
            p.Time = target;
        });
    }

    public void SeekToFraction(float fraction)
    {
        Enqueue("seeking", p =>
        {
            if (p.State is VLCState.Ended or VLCState.Stopped)
                Restart(p);
            p.Position = Math.Clamp(fraction, 0f, 0.999f);
        });
    }

    public void ApplyAudio(int volume, bool mute)
    {
        if (player == null || audioPending)
            return;
        var changed = volume != wantVolume || mute != wantMute;
        if (!changed && (audioApplied || Environment.TickCount64 < nextAudioRetry))
            return;

        wantVolume = volume;
        wantMute = mute;
        audioPending = true;
        nextAudioRetry = Environment.TickCount64 + 500;
        Enqueue("setting the volume", p =>
        {
            try
            {
                // Volume reads -1 until the audio output exists.
                var ok = p.Volume >= 0;
                if (ok && p.Volume != volume)
                    p.Volume = volume;
                if (p.Mute != mute)
                    p.Mute = mute;
                audioApplied = ok;
            }
            finally
            {
                audioPending = false;
            }
        });
    }

    private void Restart(MediaPlayer p)
    {
        p.Stop();
        p.Play();
    }

    private void Enqueue(string what, Action<MediaPlayer> action)
    {
        lock (chainLock)
        {
            commandChain = commandChain.ContinueWith(_ =>
            {
                Interlocked.Exchange(ref busySince, Environment.TickCount64);
                busyWhat = what;
                try
                {
                    if (player is { } p)
                        action(p);
                    else if (initFailed && CurrentUrl != null)
                    {
                        error = "The video player couldn't start. Check /xllog for details.";
                        errorSeq = loadSeq;
                    }
                }
                catch (Exception e)
                {
                    Plugin.Log.Error(e, $"libvlc command failed ({what})");
                }
                finally
                {
                    if (stallLogged)
                        Plugin.Log.Info($"libvlc finished {what} after " +
                                        $"{(Environment.TickCount64 - Interlocked.Read(ref busySince)) / 1000} s.");
                    busyWhat = null;
                }
            }, TaskScheduler.Default);
        }
    }

    public IDalamudTextureWrap? GetTexture()
    {
        drawFrame++;
        for (var i = retired.Count - 1; i >= 0; i--)
        {
            if (drawFrame < retired[i].FreeAtFrame)
                continue;
            retired[i].Wrap.Dispose();
            retired.RemoveAt(i);
        }

        if (frameSeq != loadSeq)
            return null;

        lock (frameLock)
        {
            if (frameWidth == 0 || frameHeight == 0 || frontBuffer == null)
                return texture;

            if (texture == null || texture.Width != frameWidth || texture.Height != frameHeight)
            {
                if (texture != null)
                    retired.Add((texture, drawFrame + 4));
                texture = Plugin.TextureProvider.CreateEmpty(
                    RawImageSpecification.Bgra32(frameWidth, frameHeight), false, false, "TimelineTheater video");
                frameDirty = true;
            }

            if (frameDirty)
            {
                Upload(texture, frontBuffer, framePitch);
                frameDirty = false;
            }
        }
        return texture;
    }

    private static void Upload(IDalamudTextureWrap wrap, byte* data, int pitch)
    {
        var device = (ID3D11Device*)Plugin.PluginInterface.UiBuilder.DeviceHandle;
        var srv = (ID3D11ShaderResourceView*)wrap.Handle.Handle;
        if (device == null || srv == null)
            return;

        ID3D11DeviceContext* ctx = null;
        ID3D11Resource* resource = null;
        device->GetImmediateContext(&ctx);
        srv->GetResource(&resource);
        try
        {
            if (ctx != null && resource != null)
                ctx->UpdateSubresource(resource, 0, null, data, (uint)pitch, 0);
        }
        finally
        {
            if (resource != null)
                resource->Release();
            if (ctx != null)
                ctx->Release();
        }
    }

    // Called from native code: an exception escaping one takes the game down, so each catches everything.

    private static uint Align32(uint n) => (n + 31) & ~31u;

    private uint OnFormat(ref IntPtr opaque, IntPtr chroma, ref uint width, ref uint height, ref uint pitches, ref uint lines)
    {
        try
        {
            // RV32 is BGRA in memory on little-endian, which is what the texture wants.
            var fourcc = "RV32"u8;
            for (var i = 0; i < 4; i++)
                ((byte*)chroma)[i] = fourcc[i];

            var pitch = Align32(width * 4);
            var rows = Align32(height);
            lock (frameLock)
            {
                FreeBuffers();
                var size = (nuint)pitch * rows;
                decodeBuffer = (byte*)NativeMemory.AlignedAlloc(size, 64);
                frontBuffer = (byte*)NativeMemory.AlignedAlloc(size, 64);
                NativeMemory.Clear(decodeBuffer, size);
                NativeMemory.Clear(frontBuffer, size);
                frameWidth = (int)width;
                frameHeight = (int)height;
                framePitch = (int)pitch;
                frameLines = (int)rows;
                frameDirty = false;
            }

            pitches = pitch;
            lines = rows;
            return 1;
        }
        catch (Exception e)
        {
            error = "The video couldn't be set up for playback.";
            Plugin.Log.Error(e, "Video format setup failed");
            return 0;  // libvlc gives up on this video instead of drawing into nothing
        }
    }

    private void OnCleanup(ref IntPtr opaque)
    {
        try
        {
            lock (frameLock)
            {
                FreeBuffers();
                frameWidth = frameHeight = framePitch = frameLines = 0;
                frameDirty = false;
            }
        }
        catch (Exception e)
        {
            Plugin.Log.Error(e, "Video cleanup failed");
        }
    }

    private IntPtr OnLock(IntPtr opaque, IntPtr planes)
    {
        *(IntPtr*)planes = (IntPtr)decodeBuffer;
        return IntPtr.Zero;
    }

    private void OnDisplay(IntPtr opaque, IntPtr picture)
    {
        try
        {
            lock (frameLock)
            {
                if (decodeBuffer == null || frontBuffer == null)
                    return;
                // RV32's fourth byte may be 0, which ImGui would draw as transparent; force it opaque.
                var count = framePitch / 4 * frameHeight;
                var src = new ReadOnlySpan<uint>(decodeBuffer, count);
                var dst = new Span<uint>(frontBuffer, count);
                var i = 0;
                if (System.Numerics.Vector.IsHardwareAccelerated)
                {
                    var alpha = new System.Numerics.Vector<uint>(0xFF000000u);
                    var step = System.Numerics.Vector<uint>.Count;
                    for (; i <= count - step; i += step)
                        (new System.Numerics.Vector<uint>(src[i..]) | alpha).CopyTo(dst[i..]);
                }
                for (; i < count; i++)
                    dst[i] = src[i] | 0xFF000000u;
                frameDirty = true;
                frameSeq = activeSeq;
            }
        }
        catch (Exception e)
        {
            Plugin.Log.Error(e, "Copying a video frame failed");
        }
    }

    private void FreeBuffers()
    {
        if (decodeBuffer != null)
            NativeMemory.AlignedFree(decodeBuffer);
        if (frontBuffer != null)
            NativeMemory.AlignedFree(frontBuffer);
        decodeBuffer = null;
        frontBuffer = null;
    }

    public void Dispose()
    {
        stallTimer.Dispose();

        // A player libvlc finishes creating after unload would call into unloaded code.
        initTask.Wait(TimeSpan.FromSeconds(60));

        // On the worker, so a stuck stop can't hang the game. Stop first so the decoder is done with the buffers.
        Task last;
        lock (chainLock)
        {
            commandChain = commandChain.ContinueWith(_ =>
            {
                try
                {
                    player?.Stop();
                    player?.Dispose();
                    currentMedia?.Dispose();
                    libVlc?.Dispose();
                }
                catch (Exception e)
                {
                    Plugin.Log.Error(e, "Shutting libvlc down failed");
                }
            }, TaskScheduler.Default);
            last = commandChain;
        }

        if (last.Wait(TimeSpan.FromSeconds(5)))
        {
            lock (frameLock)
                FreeBuffers();
        }
        else
        {
            // libvlc may still be writing into the frame buffers; leaking them is the safe choice.
            Plugin.Log.Warning("libvlc didn't shut down in time; leaving its buffers allocated.");
            DumpVlcLog();
        }
        texture?.Dispose();
        foreach (var (wrap, _) in retired)
            wrap.Dispose();
        retired.Clear();
    }
}
