// The sound of a computer without its screen: agreement, permission, its own epoch next to a screen, and stereo playback.
using System.Collections.Concurrent;
using System.Text;
using QuicNet.Protocols;
using QuicNet.Video;
using QuicPunch.Audio;
using QuicPunch.Helpers;
using QuicPunch.Permissions;
using QuicPunchTests.Fixtures;
using static QuicPunchTests.Fixtures.CallPair;

namespace QuicPunchTests.Tests;

public static class SoundShareTests
{
    private sealed class Speaker : INativeAudioBackend
    {
        public readonly ConcurrentQueue<short[]> Played = new();
        public string Name => "Test speaker";
        public bool IsSupported => true;
        public int PlaybackChannels { get; set; } = 1;
        public IReadOnlyList<AudioDeviceInfo> GetInputDevices() => [];
        public IReadOnlyList<AudioDeviceInfo> GetOutputDevices() => [];
        public bool StartCapture(Action<short[]> onPcmSamples, string? deviceId = null) => true;
        public void StopCapture() { }
        public bool StartPlayback(string? deviceId = null) => true;
        public void PlaySamples(short[] samples) => Played.Enqueue(samples.ToArray());
        public void StopPlayback() { }
        public void Dispose() { }
        public double Loudness(int channel) => Played.Where(frame => frame.Length == 960)
            .SelectMany(frame => frame.Where((_, index) => index % 2 == channel)).Select(sample => Math.Abs((double)sample)).DefaultIfEmpty().Max();
    }

    private sealed class FakeCapture(Func<byte[], Task> packet) : ISystemAudioCapture
    {
        public event Action<Exception>? Failed;
        public bool Closed;
        public void Fail() => Failed?.Invoke(new IOException("device lost"));
        public async Task PlayAsync(int packets = 20)
        {
            for (int i = 0; i < packets && !Closed; i++) { await packet(LeftTone(i * 960)); await Task.Delay(15); }
        }
        public ValueTask DisposeAsync() { Closed = true; return default; }
    }

    // Only the left channel sounds: mono playback would put it in both.
    private static byte[] LeftTone(int start)
    {
        byte[] pcm = ScreenAudioTests.Tone(960, start);
        for (int i = 2; i < pcm.Length; i += 4) pcm[i] = pcm[i + 1] = 0;
        return pcm;
    }

    public static async Task RunAsync()
    {
        TestPlayoutBuffer();
        await TestCallAsync();
        Console.WriteLine("PASS Sound of the computer without its screen: agreement, permission, epochs, one capture, failures and stereo playback.");
    }

    private static void TestPlayoutBuffer()
    {
        var buffer = new StereoPlayoutBuffer();
        short[] frame = new short[960];
        buffer.Push(ScreenAudioTests.Tone(960));
        buffer.Read(frame);
        Check(frame.All(sample => sample == 0) && buffer.BufferedMs == 20, "Playback started before its reserve was ready.");
        // Ten seconds from a clock that runs 0.1 % faster: no steps and a bounded delay.
        int sent = 960, previousLeft = 0, step = 0;
        for (int i = 0; i < 1000; i++)
        {
            int upTo = (int)((i + 1) * 480 * 1.001) + 80 * 48;
            if (upTo > sent) { buffer.Push(ScreenAudioTests.Tone(upTo - sent, sent)); sent = upTo; }
            buffer.Read(frame);
            for (int s = 0; s < frame.Length; s += 2) { step = Math.Max(step, Math.Abs(frame[s] - previousLeft)); previousLeft = frame[s]; }
        }
        Check(step < 900, $"Playback has clicks: a step of {step}.");
        Check(buffer.BufferedMs is > 60 and < 130, $"The delay is not bounded: {buffer.BufferedMs:F0} ms.");
        buffer.Push(ScreenAudioTests.Tone(48_000));
        Check(buffer.BufferedMs <= 80, "Late sound was kept instead of skipped.");
        for (int i = 0; i < 20; i++) buffer.Read(frame);
        Check(buffer.BufferedMs == 0 && frame.All(sample => sample == 0), "An empty buffer must end in silence.");
    }

    private static async Task TestCallAsync()
    {
        Speaker speaker = new();
        await using var call = await CallPair.CreateAsync(speaker);
        var (ana, luis, anaPeer, luisPeer, qcc, store) = (call.Ana, call.Luis, call.AnaPeer, call.LuisPeer, call.Qcc, call.Store); // Ana hears the computer of Luis.
        List<FakeCapture> captures = [];
        luis.SoundCaptureSupported = ana.SoundCaptureSupported = () => true;
        luis.StartSoundCapture = packet => { var capture = new FakeCapture(packet); captures.Add(capture); return Task.FromResult<ISystemAudioCapture>(capture); };
        ana.StartSoundCapture = _ => throw new InvalidOperationException("the wrong computer was captured");

        int screenAudio = 0, taken = 0, offered = 0, interrupted = 0;
        ana.OnScreenAudioReceived += (_, _) => Interlocked.Increment(ref screenAudio);
        ana.SoundOffered += _ => offered++;
        luis.SoundTaken += _ => taken++;
        luis.SoundInterrupted += (_, _) => interrupted++;
        await call.ConnectAsync();
        SoundShareStatus Hears() => ana.GetShareStatus().peers.Single().audio;
        SoundShareStatus Sends() => luis.GetShareStatus().peers.Single().audio;
        Check(Hears().unavailable == null, "The sound of the other computer is not offered.");
        var luisSide = call.LuisSide;
        var anaSide = call.AnaSide;

        // Both ends live in this process and only the first call turns its output on.
        ana.AudioService.Start();

        // Sent by its owner: no permission, no screen, stereo and its own volume.
        await luis.StartSoundAsync(anaPeer.Id);
        await WaitAsync(() => Hears().receiving == "active" && offered == 1, "The sound was not announced.");
        Check(Sends() is { sending: "active", automatic: false } && luis.SendsSound && !ana.SendsSound, "The sender does not show that it is heard.");
        await captures[0].PlayAsync(30);
        await WaitAsync(() => speaker.Loudness(0) > 8000, "The sound did not reach the speakers.");
        Check(speaker.Loudness(1) < 600, $"The sound was not played in stereo: {speaker.Loudness(1)}.");
        Check(screenAudio == 0 && !anaSide.IsRemoteScreenSharing, "The sound was taken for that of a screen.");
        ana.AudioService.SetSoundVolume(luisPeer.Id, .25f);
        Check(Hears().volume == .25f && ana.AudioService.GetPeerVolume(luisPeer.Id) == 1, "The volume of the sound is the volume of the voice.");
        await Task.Delay(400);
        speaker.Played.Clear();
        await captures[0].PlayAsync(20);
        Check(speaker.Loudness(0) is > 1500 and < 4500, $"The volume was not applied: {speaker.Loudness(0)}.");

        // An old state that arrives late must not change anything.
        await luisSide.SendFrameAsync(VoiceCallHandler.FrameTypeShare, Encoding.UTF8.GetBytes("{\"action\":\"state\",\"kind\":\"audio\",\"epoch\":0,\"revision\":1}"));
        await luisSide.SendFrameAsync(VoiceCallHandler.FrameTypeShare, Encoding.UTF8.GetBytes("not json"));
        await Task.Delay(150);
        Check(Hears().receiving == "active", "An outdated state stopped the sound.");

        // A screen next to it: one capture, no sound twice, and its end does not touch this flow.
        await VoiceCallHandler.StartScreenShareAsync(320, 180, codecId: 1, fps: 30);
        luis.SystemAudioShareId = "screen-1";
        await luis.StartSystemAudioAsync("screen-1");
        await WaitAsync(() => anaSide.IsRemoteScreenSharing, "The screen did not start.");
        speaker.Played.Clear();
        await captures[0].PlayAsync(20);
        await WaitAsync(() => speaker.Loudness(0) > 1500, "The screen cut the sound.");
        Check(captures.Count == 1 && screenAudio == 0, $"The same sound was captured or sent twice ({captures.Count}, {screenAudio}).");
        // With a window open, the sound follows the picture and is not played here too.
        ana.HasPlaybackWindow = () => true;
        await captures[0].PlayAsync(5);
        await WaitAsync(() => screenAudio > 0, "The window did not get the sound of the picture.");
        ana.HasPlaybackWindow = null;
        await VoiceCallHandler.StopScreenShareAsync();
        await WaitAsync(() => !anaSide.IsRemoteScreenSharing, "The screen did not stop.");
        speaker.Played.Clear();
        await captures[0].PlayAsync(20);
        await WaitAsync(() => speaker.Loudness(0) > 1500 && !captures[0].Closed, "The end of the screen ended the sound.");

        // Closing the picture of a contact does not close its sound; whoever listens can also stop it.
        await ana.StopReceivingSoundAsync(luisPeer.Id);
        await WaitAsync(() => Sends().sending == "off" && captures[0].Closed, "The capture stayed open with nobody listening.");
        Check(Hears() is { receiving: "off", reason: null }, "Whoever stopped the sound needs no explanation.");

        // Without permission there is a question, and its answer is what counts.
        var questions = new ConcurrentQueue<HandshakeRequest>();
        TaskCompletionSource<HandshakeDecision> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        qcc.Manager.HandshakeRequested += (request, ct) => { questions.Enqueue(request); return answer.Task.WaitAsync(ct); };
        await ana.RequestSoundAsync(luisPeer.Id);
        await WaitAsync(() => questions.Count == 1, "Nobody was asked.");
        Check(questions.TryPeek(out var question) && question.Capability == PermissionCatalog.AudioListen && question.PeerId == anaPeer.Id &&
            question.ProtocolId != luis.ProtocolId && question.Title != null, "The question does not say what is being asked.");
        Check(Hears().receiving == "waiting" && Sends().sending == "off" && captures.Count == 1, "The sound started before the answer.");
        answer.SetResult(new(true, null, null));
        await WaitAsync(() => Hears().receiving == "active" && Sends() is { sending: "active", automatic: false }, "Accepting did not start the sound.");
        Check(offered == 1 && taken == 0, "A requested sound must not be announced as a surprise.");

        // A rule that forbids it cuts what was accepted, without waiting for the next packet.
        store.Permissions.SetContactRule(anaPeer.CertHash, PermissionCatalog.AudioListen, PermissionEffect.Deny);
        luis.RefreshShares();
        await WaitAsync(() => Hears() is { receiving: "off", reason: not null } && captures[^1].Closed, "Withdrawing the permission did not cut the sound.");
        await ana.RequestSoundAsync(luisPeer.Id);
        await WaitAsync(() => Hears() is { receiving: "off", reason: not null }, "A forbidden request was not refused.");
        Check(questions.Count == 1, "A forbidden request still asked the person.");

        // Permission given before: it starts alone, says so, and ends with the permission.
        store.Permissions.SetContactRule(anaPeer.CertHash, PermissionCatalog.AudioListen, PermissionEffect.Allow);
        await ana.RequestSoundAsync(luisPeer.Id);
        await WaitAsync(() => Hears().receiving == "active" && Sends() is { sending: "active", automatic: true } && taken == 1, "The permission did not start the sound.");
        store.Permissions.SetContactRule(anaPeer.CertHash, PermissionCatalog.AudioListen, PermissionEffect.Ask);
        await captures[^1].PlayAsync(2);
        await WaitAsync(() => Hears().receiving == "off" && Sends().sending == "off", "An automatic flow survived its permission.");

        // Repeated questions wait, and a withdrawn one leaves nothing behind.
        await ana.RequestSoundAsync(luisPeer.Id);
        await WaitAsync(() => Hears() is { receiving: "off", reason: not null }, "The same question was repeated without a pause.");
        Check(questions.Count == 1, "A contact could insist without a pause.");
        luisSide.SoundQuestion.Next = 0;
        answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await ana.RequestSoundAsync(luisPeer.Id);
        await WaitAsync(() => questions.Count == 2, "The second question did not arrive.");
        await ana.StopReceivingSoundAsync(luisPeer.Id);
        await WaitAsync(() => luisSide.SoundQuestion.Pending == null, "The question stayed after being withdrawn.");
        answer.TrySetResult(new(true, null, null));
        await Task.Delay(150);
        Check(Hears() is { receiving: "off", reason: null } && Sends().sending == "off", "A withdrawn question started the sound.");

        // A capture that dies ends the flow on both sides and says why.
        await luis.StartSoundAsync(anaPeer.Id);
        await WaitAsync(() => Hears().receiving == "active", "The sound did not start again.");
        captures[^1].Fail();
        await WaitAsync(() => Hears() is { receiving: "off", reason: not null } && Sends().sending == "off" && interrupted == 1, "A failed capture looks alive.");

        // The intention belongs to the call and not to its connection: a new hello brings the sound back.
        await luis.StartSoundAsync(anaPeer.Id);
        await WaitAsync(() => Hears().receiving == "active", "The sound did not start after a failure.");
        uint epoch = luisSide.SoundEpoch;
        Volatile.Write(ref luisSide.SoundEpoch, 0);
        luisSide.RemoteShareVersion = 0;
        await anaSide.SendFrameAsync(VoiceCallHandler.FrameTypeShare, Encoding.UTF8.GetBytes("{\"action\":\"hello\",\"version\":1,\"kinds\":{\"audio\":\"screen\"}}"));
        await WaitAsync(() => luisSide.SoundEpoch > epoch && anaSide.RemoteSoundEpoch == luisSide.SoundEpoch, "The sound did not come back with the connection.");
        try { await luis.RequestSoundAsync(anaPeer.Id); throw new Exception("A device that needs its screen was asked for its sound."); }
        catch (ArgumentException ex) { Check(ex.Message.Contains("pantalla"), "The reason does not mention the screen."); }

        // Older versions never say hello.
        luisSide.RemoteShareVersion = 0;
        try { await luis.StartSoundAsync(anaPeer.Id); throw new Exception("The sound was sent to a version that cannot play it."); }
        catch (ArgumentException ex) { Check(ex.Message.Contains("actualizar"), "The reason does not mention the update."); }

        luis.Hangup(anaPeer.Id);
        await WaitAsync(() => captures[^1].Closed && luis.GetShareStatus().peers.Length == 0, "The end of the call left the capture open.");
    }
}
