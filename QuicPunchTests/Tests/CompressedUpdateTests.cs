using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using QuicNet.Updates;

namespace QuicPunchTests.Tests;

internal static class CompressedUpdateTests
{
    private static void Check(bool value, string reason) { if (!value) throw new Exception(reason); }
    private sealed class Downloads(byte[] manifest, byte[] compressed) : HttpMessageHandler
    {
        internal int PackedRequests, RawRequests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            bool feed=request.RequestUri!.AbsolutePath.EndsWith(".json");
            if(!feed) { if(request.RequestUri.AbsolutePath.EndsWith(".zst")) PackedRequests++; else RawRequests++; }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(feed?manifest:compressed)});
        }
    }
    internal static async Task RunAsync()
    {
        string root=Path.Combine(Path.GetTempPath(),"QuicNet-zstd-test-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            VerifyArchitectures();
            string input=Path.Combine(root,"input"),packed=Path.Combine(root,"input.zst"),output=Path.Combine(root,"output");
            await VerifyLegacyFrameAsync(Path.Combine(root, "legacy.zst"), output);
            byte[] bytes=Enumerable.Range(0,150000).Select(i=>(byte)(i%173)).ToArray();
            await File.WriteAllBytesAsync(input,bytes);
            await UpdateCompression.CompressAsync(input,packed);
            await UpdateCompression.DecompressAsync(packed,output,bytes.Length);
            Check((await File.ReadAllBytesAsync(output)).AsSpan().SequenceEqual(bytes),"High-window Zstandard round-trip failed");
            byte[] dictionary = new byte[65536];
            new Random(1234).NextBytes(dictionary);
            byte[] dictionaryPayload = dictionary.Concat(dictionary).ToArray();
            await File.WriteAllBytesAsync(input, dictionaryPayload);
            await UpdateCompression.CompressAsync(input, packed, dictionary);
            await UpdateCompression.DecompressAsync(packed, output, dictionaryPayload.Length, dictionary);
            Check((await File.ReadAllBytesAsync(output)).AsSpan().SequenceEqual(dictionaryPayload), "Zstandard dictionary round-trip failed");
            Check(new FileInfo(packed).Length < dictionaryPayload.Length / 4, "Dictionary was not used for compression");
            bool missingDictionaryRejected = false;
            try { await UpdateCompression.DecompressAsync(packed, output, dictionaryPayload.Length); }
            catch (IOException) { missingDictionaryRejected = true; }
            catch (InvalidDataException) { missingDictionaryRejected = true; }
            Check(missingDictionaryRejected, "Dictionary-compressed frame accepted without its dictionary");
            try { await UpdateCompression.CompressAsync(input, packed, Array.Empty<byte>()); throw new Exception("Empty dictionary accepted"); } catch (InvalidDataException) { }
            await File.WriteAllBytesAsync(input, bytes);
            await UpdateCompression.CompressAsync(input, packed);
            try{await UpdateCompression.DecompressAsync(packed,output,bytes.Length-1);throw new Exception("Decompression exceeded signed size");}catch(InvalidDataException){}
            try{await UpdateCompression.DecompressAsync(packed,output,bytes.Length+1);throw new Exception("Truncated output accepted");}catch(InvalidDataException){}
            byte[] compressed=await File.ReadAllBytesAsync(packed);
            using var signer=new UpdateSigner();var key=signer.Keys;
            string Hash(byte[] data)=>Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            byte[] Manifest(string platform,string? compressedHash=null,string? rawHash=null,int window=27,string? compressedUrl=null,string? rawSha3=null,string? packedSha3=null)
            {
                string url="releases/test/app"+UpdateManifest.PlatformExtension(platform);
                var payload=JsonSerializer.SerializeToUtf8Bytes(new {schema=1,channel="stable",signaturePolicy="rsa+mldsa65-v2",legacyBridge=true,version="9.9.9",build=ReleaseIdentity.Build+100,
                    artifacts=new Dictionary<string,object>{[platform]=new{url,sha3_384=rawSha3??UpdateSigner.Digest(bytes),sha256=rawHash??Hash(bytes),size=bytes.Length,compressed=new{algorithm="zstd",url=compressedUrl??url+".zst",sha3_384=packedSha3??UpdateSigner.Digest(compressed),sha256=compressedHash??Hash(compressed),size=compressed.Length,windowLog=window}}}});
                return signer.Sign(payload);
            }
            foreach(string platform in new[]{"win-x64","android-arm64","linux-x64","linux-arm64"})
            {
                signer.VerifyPreviousReader(Manifest(platform),"stable",platform);
                int installs=0;
                var handler=new Downloads(Manifest(platform),compressed);
                using var updater=new AutoUpdateService(Path.Combine(root,platform),platform,async(path,artifact,automatic)=>
                {await UpdateManifest.VerifyFileAsync(path,artifact);Check((await File.ReadAllBytesAsync(path)).AsSpan().SequenceEqual(bytes),"Installer received compressed data");installs++;return true;},handler,key);
                await updater.CheckAsync();await updater.InstallAsync();
                Check(installs==1&&handler.PackedRequests==1&&handler.RawRequests==0,"Updater did not choose verified Zstandard: "+updater.Status.Message);
                Check(!Directory.GetFiles(Path.Combine(root,platform,"updates"),"*.partial*").Any(),"Temporary compressed file leaked");
            }
            foreach(var manifest in new[]{Manifest("win-x64",rawSha3:new string('0',96)),Manifest("win-x64",packedSha3:new string('0',96)),Manifest("win-x64",compressedHash:new string('0',64)),Manifest("win-x64",rawHash:new string('0',64))})
            {
                int installs=0;
                using var updater=new AutoUpdateService(Path.Combine(root,Guid.NewGuid().ToString("N")),"win-x64",(_,_,_)=>{installs++;return Task.FromResult(true);},new Downloads(manifest,compressed),key);
                await updater.CheckAsync();await updater.InstallAsync();Check(installs==0&&updater.Status.Stage=="error"&&updater.ReadyPath==null,"Corrupt compressed/raw data reached installer");
            }
            foreach(var (platform,other) in new[]{("linux-x64","linux-arm64"),("linux-arm64","linux-x64"),("ffmpeg-linux-x64","ffmpeg-linux-arm64"),("ffmpeg-linux-arm64","ffmpeg-linux-x64")})
            {
                var feed=new Uri(ReleaseIdentity.FeedUrl);
                UpdateSigner.Parse(Manifest(platform,compressedUrl:$"releases/test/QuicNet-{platform}.bin.zst"),feed,platform,key);
                // A release without this architecture has no update for it; it never falls back to the other one.
                try{UpdateSigner.Parse(Manifest(other),feed,platform,key);throw new Exception("A package of another architecture was offered");}catch(KeyNotFoundException){}
                try{UpdateSigner.Parse(Manifest(platform,compressedUrl:$"releases/test/QuicNet-{other}.bin.zst"),feed,platform,key);throw new Exception("A mislabelled package of another architecture was accepted");}catch(InvalidDataException){}
            }
            foreach(var manifest in new[]{Manifest("win-x64",window:28),Manifest("win-x64",compressedUrl:"https://evil.test/app.exe.zst")})
                try{UpdateSigner.Parse(manifest,new Uri(ReleaseIdentity.FeedUrl),"win-x64",key);throw new Exception("Unsafe compressed metadata accepted");}catch(InvalidDataException){}
        }
        finally{Directory.Delete(root,true);}
    }

    private static void VerifyArchitectures()
    {
        Check(ReleaseIdentity.GetDesktopPlatform(true,Architecture.X64)=="win-x64"&&ReleaseIdentity.GetDesktopPlatform(false,Architecture.X64)=="linux-x64"&&
            ReleaseIdentity.GetDesktopPlatform(false,Architecture.Arm64)=="linux-arm64"&&ReleaseIdentity.GetDesktopPlatform(true,Architecture.Arm64)==null&&
            ReleaseIdentity.GetDesktopPlatform(false,Architecture.X86)==null,"Wrong update platform for an architecture");
        Check(QuicNet.Video.LinuxFfmpegPackage.GetPlatform(Architecture.X64)=="ffmpeg-linux-x64"&&QuicNet.Video.LinuxFfmpegPackage.GetPlatform(Architecture.Arm64)=="ffmpeg-linux-arm64"&&
            QuicNet.Video.LinuxFfmpegPackage.GetPlatform(Architecture.Arm)==null,"Wrong FFmpeg package for an architecture");
        var x64=QuicPunch.TorRuntimeManager.GetBundle(false,true,Architecture.X64);
        var arm64=QuicPunch.TorRuntimeManager.GetBundle(false,true,Architecture.Arm64);
        Check(x64.Url.Contains("linux-x86_64")&&arm64.Url.Contains("linux-aarch64")&&x64.Sha256!=arm64.Sha256&&x64.Platform!=arm64.Platform,"Wrong Tor bundle for an architecture");
        try{QuicPunch.TorRuntimeManager.GetBundle(true,false,Architecture.Arm64);throw new Exception("Tor bundle invented for an unsupported platform");}catch(PlatformNotSupportedException){}
    }

    private static async Task VerifyLegacyFrameAsync(string packed, string output)
    {
        // Produced by the former release tool using ZstdSharp.Port 0.8.8 and a 128 MiB window.
        byte[] frame = Convert.FromHexString(
            "28B52FFD008815020002040E11A06F3837FB84ECDB90A38139420A555C031D3A34E0977074948795F4D330FB56F9F97F93955DD2B74DB1FF4991F24567B9E377811A2501010040EFA08628");
        byte[] expected = "QuicNet legacy update fixture written with ZstdSharp.Port 0.8.8."u8.ToArray();
        byte[] payload = Enumerable.Range(0, 8).SelectMany(_ => expected).ToArray();

        await File.WriteAllBytesAsync(packed, frame);
        await UpdateCompression.DecompressAsync(packed, output, payload.Length);
        Check((await File.ReadAllBytesAsync(output)).AsSpan().SequenceEqual(payload),
            "An update compressed by the former release tool no longer decompresses");

        frame[5] = 0x90; // The window descriptor now requests 256 MiB.
        await File.WriteAllBytesAsync(packed, frame);
        try
        {
            await UpdateCompression.DecompressAsync(packed, output, payload.Length);
            throw new Exception("A Zstandard frame exceeding the window limit was accepted");
        }
        catch (IOException) { } // The .NET decoder reports a window limit violation as an I/O error.
    }
}
