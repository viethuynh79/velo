using System.Text;
using System.Text.RegularExpressions;

namespace Olaz.Core.Runtime;

/// <summary>
/// Renderer bundle patches served on-the-fly out of <c>app.asar</c> (ported from <c>OfficialClientHost.swift</c>):
/// <list type="bullet">
///   <item><c>dal-worker.*.js</c>: prepends <see cref="WorkerPrelude"/> so sync-v2 sub-worker initializes its DB client and logs errors.</item>
///   <item><c>sync-v2-sub-worker.*.js</c>: exposes webpack <c>require</c> as <c>self.__swReq</c>.</item>
///   <item><c>lazy/main-startup.*.js</c>: hooks <c>window.__swzGlobalIdFallback</c> when <c>getGlobalIdsFromUserIds</c> leaves 1-1 ids unmapped.</item>
/// </list>
/// </summary>
public static class WorkerPatches
{
    private static readonly Regex SyncGlobalIdRegex = new(
        @"([A-Za-z_$][A-Za-z0-9_$]*)\.resolveWithRetry\(([A-Za-z_$][A-Za-z0-9_$]*),\(([A-Za-z_$][A-Za-z0-9_$]*)=>([A-Za-z_$][A-Za-z0-9_$]*)\.default\.getGlobalIdsFromUserIds\(\3\)\)\)",
        RegexOptions.Compiled);

    private static readonly byte[] WebpackTail = Encoding.UTF8.GetBytes("=function(e){var t=[],n=a[e]");

    public const string WorkerPrelude = """
        (() => {
          const fwd = (k, v) => { try { self.postMessage({ __zhostLog: k + ' ' + String(v).slice(0, 300) }); } catch {} };
          self.__zhostFwd = fwd;
          const errText = (e) => e ? (e.name || '') + ': ' + (e.message || e) : String(e);
          self.addEventListener('error', (e) => fwd('error', e.message));
          self.addEventListener('unhandledrejection', (e) => fwd('unhandledrejection', errText(e.reason)));
          for (const lvl of ['warn', 'error']) { const o = console[lvl]; console[lvl] = (...a) => { fwd('console.' + lvl, a.map((x) => x instanceof Error ? errText(x) : (typeof x === 'string' ? x : '')).join(' ')); return o.apply(console, a); }; }
          const ensureDatabaseClient = () => {
            try {
              const req = self.__swReq;
              if (!req || !req.c) { fwd('webpack require not exposed', ''); return; }
              for (const id of Object.keys(req.c)) {
                try {
                  const d = req.c[id] && req.c[id].exports && req.c[id].exports.default;
                  if (d && typeof d.getInstance === 'function' && String(d.getInstance).includes('createQueryBuilder')) { d.getInstance(); fwd('database client ready', id); return; }
                } catch (e) {}
              }
              fwd('database client accessor not found', '');
            } catch (e) { fwd('database client setup failed', errText(e)); }
          };
          if (typeof self.importScripts === 'function') {
            const imp = self.importScripts;
            self.importScripts = function (...urls) {
              const fixed = urls.map((u) => {
                const s = String(u);
                return /search-worker\.[a-f0-9]+\.css(\?.*)?$/i.test(s) ? s.replace(/\.css(\?.*)?$/i, '.js$1') : u;
              });
              const r = imp.apply(this, fixed);
              if (fixed.some((u) => /sync-v2-sub-worker/.test(String(u)))) ensureDatabaseClient();
              return r;
            };
          }
          if (typeof IDBDatabase !== 'undefined') {
            const tx = IDBDatabase.prototype.transaction;
            IDBDatabase.prototype.transaction = function (...a) {
              const t = tx.apply(this, a);
              t.addEventListener('abort', () => fwd('idb-abort', errText(t.error)));
              return t;
            };
          }
        })();

        """;

    public static byte[] TransformAsset(string path, byte[] data)
    {
        if (path.StartsWith("/dal-worker.", StringComparison.OrdinalIgnoreCase) && path.EndsWith(".js", StringComparison.OrdinalIgnoreCase))
        {
            var preludeBytes = Encoding.UTF8.GetBytes(WorkerPrelude);
            var combined = new byte[preludeBytes.Length + data.Length];
            Buffer.BlockCopy(preludeBytes, 0, combined, 0, preludeBytes.Length);
            Buffer.BlockCopy(data, 0, combined, preludeBytes.Length, data.Length);
            return combined;
        }
        if (path.StartsWith("/sync-v2-sub-worker.", StringComparison.OrdinalIgnoreCase) && path.EndsWith(".js", StringComparison.OrdinalIgnoreCase))
        {
            return ExposeWebpackRequire(data);
        }
        if (path.StartsWith("/lazy/main-startup.", StringComparison.OrdinalIgnoreCase) && path.EndsWith(".js", StringComparison.OrdinalIgnoreCase))
        {
            return PatchSyncGlobalIdResolver(data);
        }
        return data;
    }

    public static byte[] PatchSyncGlobalIdResolver(byte[] data)
    {
        var source = Encoding.UTF8.GetString(data);
        var matches = SyncGlobalIdRegex.Matches(source);
        if (matches.Count != 1) return data;

        var m = matches[0];
        var svc = m.Groups[1].Value;
        var ids = m.Groups[2].Value;
        var arg = m.Groups[3].Value;
        var mgr = m.Groups[4].Value;

        var replacement =
            $"{svc}.resolveWithRetry({ids},(async {arg}=>{{let __r=await {mgr}.default.getGlobalIdsFromUserIds({arg})||{{}};" +
            $"const __m={arg}.filter(__i=>!__r[__i]),__f=window.__swzGlobalIdFallback;" +
            $"if(__m.length&&typeof __f===\"function\")try{{__r=Object.assign({{}},__r,await __f(__m))}}catch(__e){{}}return __r}}))";

        var patched = string.Concat(source.AsSpan(0, m.Index), replacement, source.AsSpan(m.Index + m.Length));
        return Encoding.UTF8.GetBytes(patched);
    }

    public static byte[] ExposeWebpackRequire(byte[] data)
    {
        var span = data.AsSpan();
        var idx = span.IndexOf(WebpackTail);
        if (idx < 2) return data;
        if (span[(idx + WebpackTail.Length)..].IndexOf(WebpackTail) >= 0) return data; // ambiguous
        if (span[idx - 1] != (byte)'e' || span[idx - 2] != (byte)'.') return data;

        static bool IsIdent(byte c) =>
            (c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_' || c == '$';

        var identEnd = idx - 2;
        var identStart = identEnd;
        while (identStart > 0 && IsIdent(span[identStart - 1])) identStart--;
        if (identStart >= identEnd || (span[identStart] >= '0' && span[identStart] <= '9')) return data;
        if (identStart <= 0 || (span[identStart - 1] != (byte)';' && span[identStart - 1] != (byte)'}')) return data;

        var ident = Encoding.UTF8.GetString(span[identStart..identEnd]);
        var inject = Encoding.UTF8.GetBytes($"self.__swReq={ident};");
        var outBytes = new byte[data.Length + inject.Length];
        Buffer.BlockCopy(data, 0, outBytes, 0, identStart);
        Buffer.BlockCopy(inject, 0, outBytes, identStart, inject.Length);
        Buffer.BlockCopy(data, identStart, outBytes, identStart + inject.Length, data.Length - identStart);
        return outBytes;
    }

    public static string GetMimeType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".js" or ".mjs" or ".jsapi" => "text/javascript; charset=utf-8",
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".wasm" => "application/wasm",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".ico" => "image/x-icon",
        ".woff" => "font/woff",
        ".woff2" => "font/woff2",
        ".ttf" => "font/ttf",
        ".mp3" => "audio/mpeg",
        ".ogg" => "audio/ogg",
        ".wav" => "audio/wav",
        ".mp4" => "video/mp4",
        _ => "application/octet-stream"
    };
}
