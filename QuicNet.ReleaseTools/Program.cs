using QuicNet.Updates;
if (args is ["fetch", var url, var destination, var seconds])
{
    var uri = new Uri(url);
    if (uri.Scheme != Uri.UriSchemeHttps) throw new ArgumentException("Expected HTTPS.");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(int.Parse(seconds)));
    using var http = new HttpClient(QuicPunch.SecureNetwork.CreateHandler());
    using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
    response.EnsureSuccessStatusCode();
    var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".part";
    try
    {
        await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await response.Content.CopyToAsync(output, deadline.Token);
        File.Move(temporary, destination, true);
        Console.WriteLine(response.Content.Headers.ContentType?.MediaType);
    }
    finally { File.Delete(temporary); }
}
else if (args.Length == 3 && args[0] == "compress") await UpdateCompression.CompressAsync(args[1], args[2]);
else if (args.Length == 4 && args[0] == "decompress") await UpdateCompression.DecompressAsync(args[1], args[2], long.Parse(args[3]));
else if (args.Length == 4 && args[0] == "compress-dictionary") await UpdateCompression.CompressAsync(args[1], args[2], await File.ReadAllBytesAsync(args[3]));
else if (args.Length == 5 && args[0] == "decompress-dictionary") await UpdateCompression.DecompressAsync(args[1], args[2], long.Parse(args[3]), await File.ReadAllBytesAsync(args[4]));
else throw new ArgumentException("fetch url destination seconds | compress input output | decompress input output expectedSize | compress-dictionary input output dictionary | decompress-dictionary input output expectedSize dictionary");
