using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using QuicPunch;
using QuicNet.Protocols;

namespace QuicNet.WebUi.Modules;

// Files in a conversation: offers, transfers between contacts, opening and preview.
internal sealed partial class ChatApiModule
{
    private async Task<bool> HandleFilesRouteAsync(string path, HttpListenerRequest req, HttpListenerResponse resp)
    {
        if (path == "/api/chat/share-file" && req.HttpMethod == "POST")
        {
            string? peerIdStr = req.Headers["X-Peer-Id"] ?? req.QueryString["peerId"];
            if (string.IsNullOrWhiteSpace(peerIdStr) || !Guid.TryParse(peerIdStr, out var peerId))
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatApiModuleMessage18(false, "Falta el contacto o no es válido."), 400).ConfigureAwait(false);
                return true;
            }

            string fileName;
            string? b64Name = req.Headers["X-File-Name-B64"];
            if (!string.IsNullOrWhiteSpace(b64Name))
            {
                try { fileName = Encoding.UTF8.GetString(Convert.FromBase64String(b64Name)); }
                catch { fileName = "file"; }
            }
            else
            {
                fileName = req.Headers["X-File-Name"] ?? "file";
            }
            fileName = SanitizeFileName(fileName);

            string mime = req.Headers["Content-Type"] ?? "application/octet-stream";
            Guid fileId = Guid.NewGuid();
            string outboxFilePath = Path.Combine(_chatOutboxPath, $"{fileId:N}_{fileName}");

            if (!_qcc.IsTrustedPeer(peerId) || !ChatHandler.ActiveChats.ContainsKey(peerId))
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatApiModuleMessage18(false, "El contacto debe estar conectado y ser de confianza."), 409).ConfigureAwait(false);
                return true;
            }
            long totalBytes = 0;
            bool created = false;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            try
            {
                const int bufferSize = 64 * 1024;
                byte[] buffer = new byte[bufferSize];
                await using (var output = new FileStream(outboxFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    created = true;
                    while (true)
                    {
                        int read = await req.InputStream.ReadAsync(buffer.AsMemory(0, bufferSize), _fileLifetime.Token).ConfigureAwait(false);
                        if (read == 0) break;
                        totalBytes = checked(totalBytes + read);
                        if (totalBytes > WebUiContext.GetRequestBodyLimit(path)) throw new InvalidDataException("El archivo supera el tamaño máximo permitido.");
                        hash.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer.AsMemory(0, read), _fileLifetime.Token).ConfigureAwait(false);
                    }
                    if (req.ContentLength64 >= 0 && totalBytes != req.ContentLength64)
                        throw new EndOfStreamException("La carga se interrumpió antes de recibir el archivo completo.");
                    await output.FlushAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                if (created) try { File.Delete(outboxFilePath); } catch { }
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatApiModuleMessage18(false, $"No se pudo guardar el archivo: {ex.Message}"), 500).ConfigureAwait(false);
                return true;
            }

            if (!_qcc.IsTrustedPeer(peerId) || !ChatHandler.ActiveChats.ContainsKey(peerId))
            {
                try { File.Delete(outboxFilePath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatApiModuleMessage18(false, "El contacto se desconectó o perdió sus permisos durante la carga. Vuelve a intentarlo cuando esté conectado."), 409).ConfigureAwait(false);
                return true;
            }

            string sha256 = Convert.ToHexString(hash.GetHashAndReset());
            var sharedInfo = new SharedFileInfo(fileId, fileName, outboxFilePath, totalBytes, mime, peerId, sha256);
            int disappearSeconds = GetDisappearingSeconds(peerId.ToString());
            var uploadRecord = new ChatTransferRecord(peerId, fileId, fileName, totalBytes, mime, sha256,
                "", outboxFilePath, 0, "", IsUpload: true, ManagedWorkingFile: true,
                ExpiresAtUtc: disappearSeconds > 0 ? DateTime.UtcNow.AddSeconds(disappearSeconds) : null);
            string msgId = Guid.NewGuid().ToString();
            string offerPayload = JsonSerializer.Serialize(new global::QuicNet.Serialization.ChatApiModuleMessage8("file_offer", fileId.ToString(), fileName, totalBytes, sha256, mime),global::QuicNet.WebUi.WebUiContext.JsonOptions);

            WebUiServer.ChatMessage myMsg;
            lock (_chatQueueLock)
            {
                try
                {
                    _history.ReserveUpload(peerId, msgId, fileId, sha256);
                    _transferStore.Save(uploadRecord);
                }
                catch
                {
                    try { File.Delete(outboxFilePath); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    throw;
                }
                myMsg = EnqueueChat(new WebUiServer.ChatMessage(peerId.ToString(), msgId, "Me", offerPayload, DateTime.Now, true, false, uploadRecord.ExpiresAtUtc)
                    { DeliveryState = "failed" });
                _sharedFiles[fileId] = sharedInfo;
            }
            var (sent, _) = await ChatHandler.SendFileOfferAsync(peerId, LocalSenderName(peerId), fileId, fileName, totalBytes, mime, sha256,
                _fileLifetime.Token, msgId).ConfigureAwait(false);
            var stored = _history.SetDeliveryState(myMsg.PeerId, msgId, sent ? "sent" : "failed");
            if (stored != null) PublishStoredMessage(stored);
            sent |= stored?.IsConfirmed == true;

            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatApiModuleMessage23(sent, sent ? null : "El contacto se desconectó antes de recibir el archivo.", msgId, fileId.ToString(), fileName, totalBytes)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/chat/retry-file-offer" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            Guid peerId = WebUiContext.ParseGuid(doc.RootElement, "peerId");
            Guid fileId = WebUiContext.ParseGuid(doc.RootElement, "fileId");
            string messageId = WebUiContext.ParseGuid(doc.RootElement, "msgId").ToString();
            var message = _history.GetMessage(peerId.ToString(), messageId);
            if (!_qcc.IsTrustedPeer(peerId) || !_sharedFiles.TryGetValue(fileId, out var shared) || shared.PeerId != peerId ||
                !File.Exists(shared.FullPath) || message == null || !message.IsMe ||
                (message.ExpiresAtUtc is { } expiry && expiry <= DateTime.UtcNow))
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatApiModuleMessage18(false, "El adjunto ya no está disponible o el contacto no tiene permiso. Vuelve a elegir el archivo si quieres compartirlo."), 409).ConfigureAwait(false);
                return true;
            }
            using var original = JsonDocument.Parse(message.Message);
            if (!original.RootElement.TryGetProperty("fileId", out var originalId) || !originalId.TryGetGuid(out var originalFileId) || originalFileId != fileId)
                throw new InvalidDataException("La oferta no corresponde al archivo solicitado.");
            bool sent = message.IsConfirmed;
            if (!sent)
            {
                (sent, _) = await ChatHandler.SendFileOfferAsync(peerId, LocalSenderName(peerId), fileId, shared.Name,
                    shared.Size, shared.Mime, shared.Sha256, _fileLifetime.Token, messageId).ConfigureAwait(false);
                if (sent)
                {
                    var updated = _history.SetDeliveryState(peerId.ToString(), messageId, "sent");
                    if (updated != null) PublishStoredMessage(updated);
                }
            }
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatApiModuleMessage23(sent,
                sent ? null : "El contacto sigue desconectado. El archivo preparado se conserva para reintentarlo.",
                messageId, fileId.ToString(), shared.Name, shared.Size), sent ? 200 : 409).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/chat/download-file" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            Guid peerId = WebUiContext.ParseGuid(doc.RootElement, "peerId");
            Guid fileId = WebUiContext.ParseGuid(doc.RootElement, "fileId");
            try
            {
                var result = await BeginDownloadAsync(peerId, fileId, _fileLifetime.Token).ConfigureAwait(false);
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatApiModuleMessage24(true, result.Cached, result.InProgress, !result.Cached && !result.InProgress, result.Path)
                { download = GetDownloadStatuses(peerId).FirstOrDefault(r => r.fileId == fileId.ToString()) }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatApiModuleMessage18(false, ex.Message), 409).ConfigureAwait(false);
            }
            return true;
        }

        if (path == "/api/chat/cancel-file" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            Guid peerId = WebUiContext.ParseGuid(doc.RootElement, "peerId");
            Guid fileId = WebUiContext.ParseGuid(doc.RootElement, "fileId");
            var key = (peerId, fileId);
            CancelDownloadStart(peerId, fileId);
            if (_uploads.TryGetValue(key, out var upload)) upload.Cancel();
            if (_activeDownloads.TryRemove(key, out var download)) await download.DisposeAsync().ConfigureAwait(false);
            DiscardSavedDownload(peerId, fileId, preserveCompleted: true);
            await ChatHandler.CancelFileAsync(peerId, fileId, _fileLifetime.Token).ConfigureAwait(false);
            BroadcastFileState("chat_file_cancelled", peerId, fileId,
                new global::QuicNet.Serialization.ChatApiModuleMessage12(peerId.ToString(), fileId.ToString()));
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatApiModuleMessage25(true)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/chat/open-file" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            Guid fileId = WebUiContext.ParseGuid(doc.RootElement, "fileId");
            Guid peerId = WebUiContext.ParseGuid(doc.RootElement, "peerId");
            string? filePath = null;
            string? fileName = null;
            string? mime = null;
            // The client supplies an attachment ID, never authority to open an arbitrary local path.
            if (_completedDownloads.TryGetValue((peerId, fileId), out var cd))
                filePath = cd;
            else if (_sharedFiles.TryGetValue(fileId, out var sf) && sf.PeerId == peerId)
            {
                filePath = sf.FullPath;
                fileName = sf.Name;
                mime = sf.Mime;
            }

            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatApiModuleMessage18(false, "El archivo ya no está en el disco."), 404).ConfigureAwait(false);
                return true;
            }

            bool openFolder = doc.RootElement.TryGetProperty("openFolder", out var ofEl) && ofEl.GetBoolean();
            try
            {
                filePath = Path.GetFullPath(filePath);
                fileName ??= Path.GetFileName(filePath);
                mime ??= GetMimeFromExtension(Path.GetExtension(fileName));
                // Un documento puede cargar contenido de Internet al abrirse, y esa conexión no pasa por Tor.
                if (!openFolder && WebUiServer.Instance is { } server &&
                    !await server.OutsideTor.ConfirmAsync(resp, doc.RootElement, "file", fileId + "\n" + fileName).ConfigureAwait(false)) return true;
                if (FileOpener != null)
                {
                    if (openFolder) throw new NotSupportedException("En este dispositivo, abre el archivo con una aplicación compatible.");
                    await FileOpener.OpenAsync(filePath, fileName, mime, _fileLifetime.Token).ConfigureAwait(false);
                }
                else if (OperatingSystem.IsAndroid())
                    throw new NotSupportedException("La apertura de archivos no está disponible en esta versión de Android.");
                else if (openFolder)
                {
                    if (OperatingSystem.IsWindows())
                        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true });
                    else
                        Process.Start(new ProcessStartInfo { FileName = Path.GetDirectoryName(filePath) ?? filePath, UseShellExecute = true });
                }
                else if (LanApiModule.IsRunningAsAdmin())
                    throw new NotSupportedException("QuicNet está en modo administrador. Usa «Mostrar en la carpeta» y abre el archivo desde allí.");
                else if (!ReceivedFileSafety.CanOpenDirectly(filePath))
                    throw new NotSupportedException("Este tipo de archivo puede ejecutar código. Usa «Mostrar en la carpeta» y ábrelo solo si confías en quien lo envía.");
                else
                {
                    Process.Start(new ProcessStartInfo { FileName = filePath, UseShellExecute = true });
                }
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatApiModuleMessage25(true)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatApiModuleMessage18(false, ex.Message), 500).ConfigureAwait(false);
            }
            return true;
        }

        if (path == "/api/chat/view-file" && req.HttpMethod == "GET")
        {
            string? fileIdStr = req.QueryString["fileId"];
            if (string.IsNullOrWhiteSpace(fileIdStr) || !Guid.TryParse(fileIdStr, out var fileId))
            {
                resp.StatusCode = 400;
                return true;
            }

            if (FindViewableAttachment(fileId) is not { } attachment)
            {
                resp.StatusCode = 404;
                return true;
            }
            var (filePath, mime) = attachment;

            try
            {
                var fileInfo = new FileInfo(filePath);
                long totalLength = fileInfo.Length;

                // The name and type come from the sender: never let either run script here.
                bool inline = ReceivedFileSafety.CanRenderInline(mime);
                resp.ContentType = inline ? mime : "application/octet-stream";
                if (!inline) resp.Headers["Content-Disposition"] = "attachment";
                resp.Headers["Content-Security-Policy"] = ReceivedFileSafety.ContentSecurityPolicy;
                resp.AddHeader("Accept-Ranges", "bytes");

                var range = HttpByteRange.Parse(req.Headers["Range"], totalLength, out long start, out long end);
                if (range == HttpByteRange.Result.Unsatisfiable)
                {
                    resp.StatusCode = 416;
                    resp.AddHeader("Content-Range", $"bytes */{totalLength}");
                    return true;
                }
                if (range == HttpByteRange.Result.Partial)
                {
                    long rangeLength = end - start + 1;

                    resp.StatusCode = 206;
                    resp.AddHeader("Content-Range", $"bytes {start}-{end}/{totalLength}");
                    resp.ContentLength64 = rangeLength;

                    await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    fs.Seek(start, SeekOrigin.Begin);

                    byte[] buf = new byte[64 * 1024];
                    long remaining = rangeLength;
                    while (remaining > 0)
                    {
                        int toRead = (int)Math.Min(buf.Length, remaining);
                        int read = await fs.ReadAsync(buf.AsMemory(0, toRead)).ConfigureAwait(false);
                        if (read == 0) break;
                        await resp.OutputStream.WriteAsync(buf.AsMemory(0, read)).ConfigureAwait(false);
                        remaining -= read;
                    }
                }
                else
                {
                    resp.StatusCode = 200;
                    resp.ContentLength64 = totalLength;
                    await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await fs.CopyToAsync(resp.OutputStream).ConfigureAwait(false);
                }
            }
            catch
            {
                // Client aborted or socket closed
            }
            return true;
        }

        return false;
    }

    private void ReceiveFileOffer(PeerInfo peer, string msgId, ChatHandler.FileOffer offer, string sender)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        string peerId = peer.Id.ToString();
        Guid fileId = offer.FileId;
        string fileName = offer.Name;
        long fileSize = offer.Size;
        string mime = offer.Mime;
        string offerPayload = JsonSerializer.Serialize(new global::QuicNet.Serialization.ChatApiModuleMessage8("file_offer", fileId.ToString(), fileName, fileSize, offer.Sha256, mime),global::QuicNet.WebUi.WebUiContext.JsonOptions);
        WebUiServer.ChatMessage msg;
        lock (_chatQueueLock)
        {
            if (_history.IsHidden(peerId, msgId) || _history.GetMessage(peerId, msgId) != null) return;
            msg = EnqueueChat(new WebUiServer.ChatMessage(peerId, msgId, sender, offerPayload, DateTime.Now, false, true));
        }
        WebUiServer.LogEvent($"[CHAT] File offered by {sender}: {fileName} ({fileSize / 1024.0 / 1024.0:F1} MB)");
        _hub.Broadcast("chat_msg", new global::QuicNet.Serialization.ChatApiModuleMessage9(msg.PeerId, msg.MsgId, msg.Sender, msg.Message, msg.Timestamp.ToString("HH:mm:ss"), msg.IsMe, msg.IsConfirmed, ToUnixMs(msg.ExpiresAtUtc)) { timestampMs = new DateTimeOffset(msg.Timestamp).ToUnixTimeMilliseconds() });
        WebUiServer.Instance?.Notifications?.Publish("files", peer.Name ?? "Archivo recibido", fileName, "/chat.html?peer=" + peer.Id,
            Convert.ToHexString(peer.CertHash), "file-offer:" + peer.Id + ":" + msgId, chatPeerId: peer.Id);
    }

    private void StartUpload(PeerInfo peer, Guid fileId, long offset)
    {
        if (!_qcc.IsTrustedPeer(peer) || !_sharedFiles.TryGetValue(fileId, out var item) || item.PeerId != peer.Id ||
            offset < 0 || offset > item.Size || !File.Exists(item.FullPath)) return;
        var key = (peer.Id, fileId);
        lock (_fileGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _uploads.Count >= MaxConcurrentTransfers || _uploads.ContainsKey(key) ||
                !_sharedFiles.TryGetValue(fileId, out var current) || current != item || _history.IsRetired(peer.Id, fileId, true)) return;
            var state = new UploadState(_fileLifetime.Token);
            _uploads[key] = state;
            // One owned asynchronous task per transfer; blocks never create workers.
            state.Task = SendFileAsync(peer, item, offset, state);
        }
    }

    private async Task SendFileAsync(PeerInfo peer, SharedFileInfo item, long offset, UploadState state)
    {
        CancellationToken ct = state.Cancellation.Token;
        state.Cancellation.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            // On its own stream when the contact supports it; otherwise as chunks between the messages.
            await using var stream = await ChatHandler.TryOpenFileStreamAsync(peer.Id, item.FileId, offset, ct).ConfigureAwait(false);
            int bufferSize = stream != null ? ChatHandler.FileBlockBytes : ChatHandler.FileChunkBytes;
            byte[] buffer = new byte[bufferSize];
            await using var source = new FileStream(item.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (source.Length != item.Size) throw new InvalidDataException("The offered file size changed.");
            source.Seek(offset, SeekOrigin.Begin);
            long currentOffset = offset;
            DateTime lastProgress = DateTime.MinValue;
            while (currentOffset < item.Size)
            {
                ct.ThrowIfCancellationRequested();
                if (!_qcc.IsTrustedPeer(peer)) throw new UnauthorizedAccessException("Peer trust was revoked.");
                int read = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("The offered file ended early.");
                if (stream != null) await stream.WriteBlockAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                else if (!await ChatHandler.SendBinaryChunkAsync(peer.Id,
                    ChatHandler.BuildFileChunkFrame(item.FileId, currentOffset, buffer, read, false), ct).ConfigureAwait(false))
                    throw new IOException("The file connection closed before the upload finished.");
                currentOffset += read;
                state.Cancellation.CancelAfter(TimeSpan.FromMinutes(2));
                if (DateTime.UtcNow - lastProgress > TimeSpan.FromMilliseconds(150))
                {
                    lastProgress = DateTime.UtcNow;
                    BroadcastFileProgress(peer.Id, item.FileId, true, currentOffset, item.Size, emptyPercent: 100);
                }
            }
            // An explicit empty terminal frame also completes zero-byte files and fully resumed ranges.
            if (stream != null) await stream.CompleteAsync(ct).ConfigureAwait(false);
            else if (!await ChatHandler.SendBinaryChunkAsync(peer.Id,
                ChatHandler.BuildFileChunkFrame(item.FileId, currentOffset, [], 0, true), ct).ConfigureAwait(false))
                throw new IOException("Could not send the file end marker.");
            await state.Receipt.Task.WaitAsync(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
            try { _transferStore.UpdateUpload(peer.Id, item.FileId, record => record with { Completed = true, Received = record.Size }); }
            catch { WebUiServer.LogEvent("[CHAT] El contacto verificó el archivo, pero no se pudo guardar el recibo local."); }
            WebUiServer.LogEvent($"[CHAT] File received and verified by {peer.Name}: {item.Name}");
            BroadcastFileState("chat_file_sent", peer.Id, item.FileId,
                new global::QuicNet.Serialization.ChatApiModuleMessage11(peer.Id.ToString(), item.FileId.ToString(), item.Size));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!_fileLifetime.IsCancellationRequested)
                BroadcastFileState("chat_file_cancelled", peer.Id, item.FileId,
                    new global::QuicNet.Serialization.ChatApiModuleMessage12(peer.Id.ToString(), item.FileId.ToString()));
        }
        catch (Exception ex)
        {
            BroadcastFileError(peer.Id, item.FileId, ex.Message);
            await ChatHandler.CancelFileAsync(peer.Id, item.FileId, ct).ConfigureAwait(false);
        }
        finally
        {
            _uploads.TryRemove(new KeyValuePair<(Guid, Guid), UploadState>((peer.Id, item.FileId), state));
            state.Dispose();
        }
    }

    private void ConfirmUpload(PeerInfo peer, Guid fileId, string sha256)
    {
        if (_qcc.IsTrustedPeer(peer) && _sharedFiles.TryGetValue(fileId, out var item) && item.PeerId == peer.Id &&
            string.Equals(item.Sha256, sha256, StringComparison.OrdinalIgnoreCase) && _uploads.TryGetValue((peer.Id, fileId), out var upload))
            upload.Receipt.TrySetResult(true);
    }

    private async Task ReceiveFileChunkAsync(PeerInfo peer, Guid fileId, long offset, ReadOnlyMemory<byte> data, bool isEnd, CancellationToken ct)
    {
        var key = (peer.Id, fileId);
        if (!_activeDownloads.TryGetValue(key, out var download)) return;
        if (download.IsRestoring) return;
        try
        {
            if (!_qcc.IsTrustedPeer(peer)) throw new UnauthorizedAccessException("Peer trust was revoked.");
            bool completed = await download.WriteChunkAsync(peer.Id, offset, data, isEnd, ct).ConfigureAwait(false);
            if (!completed && DateTime.UtcNow - download.LastProgressBroadcastUtc > TimeSpan.FromMilliseconds(120))
            {
                download.LastProgressBroadcastUtc = DateTime.UtcNow;
                BroadcastFileProgress(peer.Id, fileId, false, download.ReceivedBytes, download.TotalSize, emptyPercent: 100);
            }
            if (!completed) return;
            ReceivedFileSafety.MarkFromInternet(download.FinalPath);
            _completedDownloads[key] = download.FinalPath;
            _activeDownloads.TryRemove(new KeyValuePair<(Guid, Guid), ChatFileDownload>(key, download));
            await download.DisposeAsync().ConfigureAwait(false);
            BroadcastFileState("chat_file_complete", peer.Id, fileId,
                new global::QuicNet.Serialization.ChatApiModuleMessage13(peer.Id.ToString(), fileId.ToString(), download.FileName, download.FinalPath, download.TotalSize));
            WebUiServer.Instance?.Notifications?.Publish("files", peer.Name ?? "Archivo recibido", download.FileName,
                "/chat.html?peer=" + peer.Id, Convert.ToHexString(peer.CertHash), chatPeerId: peer.Id);
            await ChatHandler.SendFileCompletionAsync(peer.Id, fileId, download.Sha256, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!_activeDownloads.TryRemove(new KeyValuePair<(Guid, Guid), ChatFileDownload>(key, download))) return;
            if (ex is OperationCanceledException or IOException && ex is not InvalidDataException)
            {
                await download.PauseAsync().ConfigureAwait(false);
                BroadcastDownloadPaused(peer.Id, fileId);
            }
            else
                await download.DisposeAsync().ConfigureAwait(false);
            BroadcastFileError(peer.Id, fileId, ex.Message);
            await ChatHandler.CancelFileAsync(peer.Id, fileId, ct).ConfigureAwait(false);
        }
    }

    private void BroadcastFileProgress(Guid peerId, Guid fileId, bool isUpload, long received, long total, int emptyPercent)
    {
        int percent = total > 0 ? (int)(100.0 * received / total) : emptyPercent;
        _hub.BroadcastMetric("chat_file_progress", $"{peerId}:{fileId}",
            new global::QuicNet.Serialization.ChatApiModuleMessage10(peerId.ToString(), fileId.ToString(), isUpload, received, total, percent));
    }

    private void BroadcastFileState(string type, Guid peerId, Guid fileId, object data)
    {
        _hub.DiscardMetrics("chat_file_progress", $"{peerId}:{fileId}");
        _hub.Broadcast(type, data);
    }

    private void BroadcastFileError(Guid peerId, Guid fileId, string error)
    {
        WebUiServer.LogEvent($"[CHAT] File transfer failed: {error}");
        BroadcastFileState("chat_file_error", peerId, fileId,
            new global::QuicNet.Serialization.ChatApiModuleMessage14(peerId.ToString(), fileId.ToString(), error));
    }

    private async Task MaintainTransfersAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(_fileLifetime.Token).ConfigureAwait(false))
                await MaintainDownloadsAsync(_activeDownloads.Where(e => e.Value.Inactivity >= TimeSpan.FromMinutes(2))).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_fileLifetime.IsCancellationRequested) { }
    }

    private async Task PauseForMaintenanceAsync(ChatFileDownload download)
    {
        try { await download.PauseAsync().ConfigureAwait(false); }
        catch (Exception ex)
        {
            // The manifest still points at the last durable prefix. Resume is user initiated.
            WebUiServer.LogEvent($"[CHAT] Download checkpoint failed ({ex.GetType().Name}).");
            if (!_fileLifetime.IsCancellationRequested)
                BroadcastFileError(download.PeerId, download.FileId, "No se pudo guardar el último avance. Reanuda desde el último punto guardado.");
        }
    }

    private async Task CancelPeerTransferAsync(PeerInfo peer, Guid fileId, CancellationToken ct)
    {
        var key = (peer.Id, fileId);
        bool found = _uploads.TryGetValue(key, out var upload);
        if (found)
        {
            upload!.Cancel();
            await upload.Task.ConfigureAwait(false);
        }
        if (_activeDownloads.TryRemove(key, out var download))
        {
            found = true;
            await download.PauseAsync().ConfigureAwait(false);
        }
        if (!found) return;
        BroadcastDownloadPaused(peer.Id, fileId);
    }

    private async Task CancelPeerTransfersAsync(PeerInfo peer)
    {
        foreach (var key in _downloadStarts.Keys.Where(key => key.PeerId == peer.Id)) CancelDownloadStart(key.PeerId, key.FileId);
        foreach (var entry in _uploads.Where(e => e.Key.PeerId == peer.Id)) entry.Value.Cancel();
        foreach (var entry in _activeDownloads.Where(e => e.Key.PeerId == peer.Id))
        {
            if (!_activeDownloads.TryRemove(new KeyValuePair<(Guid, Guid), ChatFileDownload>(entry.Key, entry.Value))) continue;
            await PauseForMaintenanceAsync(entry.Value).ConfigureAwait(false);
            try { BroadcastDownloadPaused(peer.Id, entry.Key.FileId); }
            catch (Microsoft.Data.Sqlite.SqliteException) { WebUiServer.LogEvent("[CHAT] Could not load saved progress."); }
        }
    }

    private static string GetMimeFromExtension(string ext)
    {
        return ext.ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".avif" => "image/avif",
            ".ico" => "image/x-icon",
            ".svg" => "image/svg+xml",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".ogg" => "audio/ogg",
            ".opus" => "audio/opus",
            ".m4a" or ".aac" => "audio/mp4",
            ".webm" => "video/webm",
            ".mp4" => "video/mp4",
            ".mov" => "video/quicktime",
            ".mkv" => "video/x-matroska",
            ".pdf" => "application/pdf",
            _ => "application/octet-stream"
        };
    }
}
