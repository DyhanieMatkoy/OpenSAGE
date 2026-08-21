using System;
using System.Collections.Generic;
using System.Numerics;
using OpenSage.Graphics.Cameras;
using OpenSage.IO;
using OpenSage.Logic.Object;
using SharpAudio;
using SharpAudio.Codec;
using SharpAudio.Codec.Wave;

namespace OpenSage.Audio;

public sealed class AudioSystem : GameSystem
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    private readonly List<AudioSource> _sources;
    private readonly Dictionary<(int, int, int, Submixer), Stack<AudioSource>> _voicePool;
    private readonly Dictionary<AudioSource, (int, int, int, Submixer)> _sourceFormats;
    private readonly Dictionary<string, AudioBuffer> _cached;
    private readonly AudioEngine _engine;
    private readonly AudioSettings _settings;
    private readonly Audio3DEngine _3dengine;
    private readonly Dictionary<AudioVolumeSlider, Submixer> _mixers;

    // One-shot voice management: the native backend destabilises under
    // voice storms (every detonation FX queues one), so cap how many are
    // alive at once and how many may be created per frame. Voices are
    // pooled per format and NEVER destroyed mid-run — destroying a voice
    // while XAudio2's processing thread still holds it races a native
    // callback and fail-fasts the process (0xC000041D).
    private const int MaxLiveVoices = 32;
    private const int MaxTotalVoices = 64;
    private const int MaxVoicesPerFrame = 4;
    private int _spawnedThisFrame;

    private readonly Random _random;

    private readonly Dictionary<string, int> _musicTrackFinishedCounts = new Dictionary<string, int>();

    private string _currentTrackName;
    private SoundStream _currentTrack;

    public AudioSystem(IGame game) : base(game)
    {
        _engine = AddDisposable(AudioEngine.CreateDefault());
        _3dengine = _engine.Create3DEngine();
        _sources = new List<AudioSource>();
        _voicePool = new Dictionary<(int, int, int, Submixer), Stack<AudioSource>>();
        _sourceFormats = new Dictionary<AudioSource, (int, int, int, Submixer)>();
        _cached = new Dictionary<string, AudioBuffer>();
        _mixers = new Dictionary<AudioVolumeSlider, Submixer>();
        _settings = game.AssetStore.AudioSettings.Current;

        CreateSubmixers();

        // TODO: Sync RNG seed from replay?
        _random = new Random();
    }

    internal override void OnSceneChanged()
    {
        _musicTrackFinishedCounts.Clear();
    }

    public void Update(Camera camera)
    {
        if (camera != null)
        {
            UpdateListener(camera);
        }

        _spawnedThisFrame = 0;

        // Finished one-shot voices go back to the pool instead of being
        // destroyed: DestroyVoice mid-run races XAudio2's processing
        // callbacks (process fail-fast 0xC000041D under FX storms).
        for (var i = _sources.Count - 1; i >= 0; i--)
        {
            var source = _sources[i];
            if (!source.IsPlaying())
            {
                source.Stop();
                _sources.RemoveAt(i);
                if (_sourceFormats.Remove(source, out var fmt))
                {
                    if (!_voicePool.TryGetValue(fmt, out var pool))
                    {
                        pool = new Stack<AudioSource>();
                        _voicePool[fmt] = pool;
                    }
                    pool.Push(source);
                }
            }
        }

        if (_currentTrack != null && !_currentTrack.IsPlaying)
        {
            _musicTrackFinishedCounts.TryGetValue(_currentTrackName, out var count);
            _musicTrackFinishedCounts[_currentTrackName] = count + 1;
            _currentTrack.Dispose();
            _currentTrack = null;
            _currentTrackName = null;
        }
    }

    private void CreateSubmixers()
    {
        // Create all available mixers
        _mixers[AudioVolumeSlider.SoundFX] = _engine.CreateSubmixer();
        _mixers[AudioVolumeSlider.SoundFX].Volume = (float)_settings.DefaultSoundVolume;

        _mixers[AudioVolumeSlider.Music] = _engine.CreateSubmixer();
        _mixers[AudioVolumeSlider.Music].Volume = (float)_settings.DefaultMusicVolume;

        _mixers[AudioVolumeSlider.Ambient] = _engine.CreateSubmixer();
        _mixers[AudioVolumeSlider.Ambient].Volume = (float)_settings.DefaultAmbientVolume;

        _mixers[AudioVolumeSlider.Voice] = _engine.CreateSubmixer();
        _mixers[AudioVolumeSlider.Voice].Volume = (float)_settings.DefaultVoiceVolume;

        _mixers[AudioVolumeSlider.Movie] = _engine.CreateSubmixer();
        _mixers[AudioVolumeSlider.Movie].Volume = (float)_settings.DefaultMovieVolume;
    }

    protected override void Dispose(bool disposeManagedResources)
    {
        // Voices are not registered with AddDisposable (see GetSound);
        // destroy them ourselves only now, at shutdown, when the audio
        // thread no longer races us.
        foreach (var source in _sources)
        {
            source.Dispose();
        }
        _sources.Clear();
        foreach (var pool in _voicePool.Values)
        {
            foreach (var source in pool)
            {
                source.Dispose();
            }
        }
        _voicePool.Clear();
        _sourceFormats.Clear();
        _cached.Clear();

        base.Dispose(disposeManagedResources);
    }

    /// <summary>
    /// Opens a cached audio file. Usually used for small audio files (.wav)
    /// </summary>
    public AudioSource GetSound(FileSystemEntry entry,
        AudioVolumeSlider? vslider = AudioVolumeSlider.None, bool loop = false)
    {
        // Diagnostic switch: JOYRIDE_SILENT=1 mutes every one-shot sound so
        // audio-stack crashes can be isolated from game-logic crashes.
        if (string.Equals(Environment.GetEnvironmentVariable("JOYRIDE_SILENT"), "1",
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        AudioBuffer buffer;

        if (!_cached.ContainsKey(entry.FilePath))
        {
            var decoder = new WaveDecoder(entry.Open());
            byte[] data = null;
            decoder.GetSamples(ref data);

            buffer = AddDisposable(_engine.CreateBuffer());
            buffer.BufferData(data, decoder.Format);

            _cached[entry.FilePath] = buffer;
        }
        else
        {
            buffer = _cached[entry.FilePath];
        }

        var mixer = (vslider.HasValue && vslider.Value != AudioVolumeSlider.None) ?
                    _mixers[vslider.Value] : null;

        var fmt = buffer.Format;
        var key = (fmt.SampleRate, fmt.BitsPerSample, fmt.Channels, mixer);

        // Reuse an idle voice with a matching format. If the budget is
        // exhausted, drop the sound like the original mixer's limits do.
        AudioSource source = null;
        if (_voicePool.TryGetValue(key, out var pool) && pool.Count > 0)
        {
            source = pool.Pop();
        }
        else if (_sources.Count < MaxLiveVoices
            && _sources.Count + PoolSize() < MaxTotalVoices
            && _spawnedThisFrame < MaxVoicesPerFrame)
        {
            source = _engine.CreateSource(mixer);
        }

        if (source == null)
        {
            return null;
        }

        source.QueueBuffer(buffer);
        _sourceFormats[source] = key;
        _sources.Add(source);
        _spawnedThisFrame++;

        return source;
    }

    private int PoolSize()
    {
        var total = 0;
        foreach (var pool in _voicePool.Values)
        {
            total += pool.Count;
        }
        return total;
    }

    private FileSystemEntry ResolveAudioEventEntry(AudioEvent ev)
    {
        if (ev.Sounds.Length == 0)
        {
            return null;
        }

        // TOOD: Check control flag before choosing at random.
        var sound = ev.Sounds[_random.Next(ev.Sounds.Length)];
        return sound.AudioFile.Value?.Entry;
    }

    private FileSystemEntry ResolveDialogEventEntry(DialogEvent ev)
    {
        return ev.File.Value.Entry;
    }

    /// <summary>
    /// Open a a music/audio file that gets streamed.
    /// </summary>
    public SoundStream GetStream(FileSystemEntry entry)
    {
        // TODO: Use submixer (currently not possible)
        return AddDisposable(new SoundStream(entry.Open(), _engine));
    }

    public void PlayAudioEvent(string eventName)
    {
        var audioEvent = Game.AssetStore.AudioEvents.GetByName(eventName);

        if (audioEvent == null)
        {
            Logger.Warn($"Missing AudioEvent: {eventName}");
            return;
        }

        PlayAudioEvent(audioEvent);
    }

    public void DisposeSource(AudioSource source)
    {
        if (source == null)
        {
            return;
        }

        if (source.IsPlaying())
        {
            source.Stop();
        }
        // Return the voice to the pool rather than destroying it (see the
        // pooling note in Update).
        if (_sources.Remove(source) && _sourceFormats.Remove(source, out var fmt))
        {
            if (!_voicePool.TryGetValue(fmt, out var pool))
            {
                pool = new Stack<AudioSource>();
                _voicePool[fmt] = pool;
            }
            pool.Push(source);
        }
    }

    private AudioSource PlayAudioEventBase(BaseAudioEventInfo baseAudioEvent, bool looping = false)
    {
        if (baseAudioEvent is not BaseSingleSound audioEvent)
        {
            return null;
        }

        var entry = baseAudioEvent switch
        {
            AudioEvent ae => ResolveAudioEventEntry(ae),
            DialogEvent de => ResolveDialogEventEntry(de),
            _ => null, // todo
        };

        if (entry == null)
        {
            Logger.Warn($"Missing Audio File: {audioEvent.Name}");
            return null;
        }

        var source = GetSound(entry, audioEvent.SubmixSlider, looping || audioEvent.Control.HasFlag(AudioControlFlags.Loop));
        if (source != null)
        {
            source.Volume = (float)audioEvent.Volume;
        }
        return source;
    }

    private void UpdateListener(Camera camera)
    {
        _3dengine.SetListenerPosition(camera.Position);
        var front = Vector3.Normalize(camera.Target - camera.Position);
        _3dengine.SetListenerOrientation(camera.Up, front);
    }

    public AudioSource PlayAudioEvent(GameObject emitter, BaseAudioEventInfo baseAudioEvent, bool looping = false)
    {
        var source = PlayAudioEventBase(baseAudioEvent, looping);
        if (source == null)
        {
            return null;
        }

        // TODO: fix issues with some units
        //_3dengine.SetSourcePosition(source, emitter.Transform.Translation);
        source.Play();
        return source;
    }

    public AudioSource PlayAudioEvent(Vector3 position, BaseAudioEventInfo baseAudioEvent, bool looping = false)
    {
        var source = PlayAudioEventBase(baseAudioEvent, looping);
        if (source == null)
        {
            return null;
        }

        _3dengine.SetSourcePosition(source, position);
        source.Play();
        return source;
    }

    public AudioSource PlayAudioEvent(BaseAudioEventInfo baseAudioEvent, bool looping = false)
    {
        var source = PlayAudioEventBase(baseAudioEvent, looping);
        if (source == null)
        {
            return null;
        }

        source.Play();
        return source;
    }

    public void PlayMusicTrack(MusicTrack musicTrack, bool fadeIn, bool fadeOut)
    {
        // TODO: fading
        StopCurrentMusicTrack(fadeOut);

        _currentTrackName = musicTrack.Name;
        _currentTrack = GetStream(musicTrack.File.Value.Entry);
        _currentTrack.Volume = (float)musicTrack.Volume;
        _currentTrack.Play();
    }

    public void StopCurrentMusicTrack(bool fadeOut = false)
    {
        // todo: fade out
        if (_currentTrack != null)
        {
            _currentTrack.Stop();
            _currentTrack.Dispose();
        }
    }

    public int GetFinishedCount(string musicTrackName)
    {
        return _musicTrackFinishedCounts.TryGetValue(musicTrackName, out var number) ? number : 0;
    }
}
