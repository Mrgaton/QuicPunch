# Remote error reporting and feedback

Automatic error reporting starts after an explicit opt-in that covers the configured destination. Users can withdraw that choice in **Ajustes → Privacidad**. Reports pause in Solo Tor, including fatal reports. The build reads `CORE_LOGS_POST_KEY` from `.env` in the repository root. Use the `quic-net` publication key from CoreServer's `LOGS_DISCORD_POST_KEYS`. Reports and feedback send through CoreServer's `POST /logs/post` using that key. For a runtime override, put a private `core-logs.json` in the QuicNet data directory and restart the app. On Windows this is `%APPDATA%\QuicPunchV17`, on Linux it is `QuicPunchV17` in the user's application data directory, and on Android it is the app's private `FilesDir`.

```json
{
  "writeToken": "<category publication key>",
  "endpoint": "https://gato.ovh/logs/post"
}
```

The endpoint is optional and defaults to the URL shown. A bundled key takes precedence for the default endpoint. A valid local configuration can set a custom HTTPS endpoint and its category key. Keep this file outside the source tree and shared backups. Reports go to `errores-windows`, `errores-linux`, or `errores-android` within the `quic-net` category. Web error reports include the page, context, message, and JavaScript stack trace within the browser diagnostic limits. QuicNet redacts recognized credentials and URL query strings and fragments. Native exceptions are reported as summaries. Delivery uses a bounded in-memory queue and retries for temporary failures.

CoreServer queues reports and feedback in memory for Discord and returns `202 Accepted`. A Discord administrator provisions the category, channels, and webhooks. Automatic reports carry the platform, version, build, and a technical summary. Backend entries include the exception type and stack without source paths when available. The client discards queued reports and cancels active delivery on withdrawal. CoreServer does not schedule deletion of posted Discord messages. HTTP rejections are recorded locally by status code. See the [release guide](auto-updates.md#claves-de-publicación-de-logs).

## Feedback

**Ajustes → Enviar comentarios** uses the same endpoint and private configuration. Windows, Linux, and Android share the `feedback` channel. Each message includes the installed version and build, platform and architecture, whether the installed build is Beta, the selected update channel, and whether a newer build is known. An unverified update status is reported explicitly. When Tor is enabled, manual feedback requires Tor for both the submission and its proof-of-work retry. Manual feedback works independently of automatic error reports.

## Pending

Document centralized diagnostics in the privacy notice, including the data sent, its purpose, the destination, retention, and available controls. Review privacy requirements before expanding collection to performance diagnostics.
