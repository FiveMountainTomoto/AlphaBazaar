using System.Net;
using System.Text;
using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Cards.Interfaces;
using BazaarGameShared.Domain.Cards.Item;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Players;
using BazaarSandbox.Runtime;
using Newtonsoft.Json.Linq;

namespace BazaarSandbox.Engine;

/// <summary>
/// A local web UI for the sandbox: edit both boards, tune any attribute on any
/// card, run the fight, watch the replay.
///
/// The simulation stays in C#. The page posts a board description and gets back
/// the same replay payload the static `--html` export embeds, so there is one
/// engine and one renderer rather than a second implementation in JavaScript
/// that would immediately drift.
/// </summary>
public static class Lab
{
    public delegate JObject Simulator(JObject request);

    /// <param name="catalog">Everything the palette needs, built once.</param>
    /// <param name="art">Resolves a card or hero name to image bytes, or null.</param>
    public static int Serve(int port, JObject catalog, Simulator simulate,
                            Func<string, byte[]?> art)
    {
        using var listener = new HttpListener();
        var prefix = $"http://127.0.0.1:{port}/";
        listener.Prefixes.Add(prefix);

        try
        {
            listener.Start();
        }
        catch (HttpListenerException error)
        {
            Console.Error.WriteLine($"cannot listen on {prefix}: {error.Message}");
            Console.Error.WriteLine("pick another port with --port N");
            return 1;
        }

        Console.WriteLine($"lab running at {prefix}");
        Console.WriteLine("Ctrl+C to stop");

        var catalogJson = Encoding.UTF8.GetBytes(catalog.ToString(Newtonsoft.Json.Formatting.None));

        while (listener.IsListening)
        {
            HttpListenerContext context;
            try { context = listener.GetContext(); }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }

            try { Handle(context, catalogJson, simulate, art); }
            catch (Exception error)
            {
                Console.Error.WriteLine($"{context.Request.RawUrl}: {error.Message}");
                TrySend(context, 500, "application/json",
                        Encoding.UTF8.GetBytes(new JObject { ["error"] = error.Message }.ToString()));
            }
        }
        return 0;
    }

    private static void Handle(HttpListenerContext context, byte[] catalogJson,
                               Simulator simulate, Func<string, byte[]?> art)
    {
        var path = context.Request.Url?.AbsolutePath ?? "/";
        switch (path)
        {
            case "/":
            case "/index.html":
                Send(context, 200, "text/html; charset=utf-8", Asset("lab.html"));
                return;

            case "/arena.css":
                Send(context, 200, "text/css; charset=utf-8", Asset("arena.css"));
                return;

            case "/player.js":
                Send(context, 200, "text/javascript; charset=utf-8", Asset("player.js"));
                return;

            case "/api/catalog":
                Send(context, 200, "application/json", catalogJson);
                return;

            case "/api/art":
            {
                var key = context.Request.QueryString["card"] ?? context.Request.QueryString["hero"];
                var bytes = key is null ? null : art(key);
                if (bytes is null) { Send(context, 404, "text/plain", Array.Empty<byte>()); return; }
                context.Response.Headers["Cache-Control"] = "max-age=86400";
                Send(context, 200, "image/webp", bytes);
                return;
            }

            case "/api/simulate":
            {
                if (context.Request.HttpMethod != "POST")
                {
                    Send(context, 405, "text/plain", Encoding.UTF8.GetBytes("POST only"));
                    return;
                }
                using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                var request = JObject.Parse(reader.ReadToEnd());
                var fight = simulate(request);
                Send(context, 200, "application/json",
                     Encoding.UTF8.GetBytes(fight.ToString(Newtonsoft.Json.Formatting.None)));
                return;
            }

            default:
                Send(context, 404, "text/plain", Encoding.UTF8.GetBytes("not found"));
                return;
        }
    }

    /// <summary>
    /// Prefers Viewer/ on disk when it can be found, so editing the page is a
    /// browser refresh rather than a rebuild. Falls back to the copy compiled
    /// into the assembly, which is what a published binary actually uses.
    /// </summary>
    private static byte[] Asset(string name)
    {
        if (SourceViewer() is { } directory)
        {
            var file = Path.Combine(directory, name);
            if (File.Exists(file)) return File.ReadAllBytes(file);
        }

        using var stream = typeof(Lab).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"{name} is missing from the build");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static string? _viewer;
    private static bool _viewerSearched;

    private static string? SourceViewer()
    {
        if (_viewerSearched) return _viewer;
        _viewerSearched = true;

        var dir = AppContext.BaseDirectory;
        for (var depth = 0; depth < 6 && dir is not null; depth++)
        {
            var candidate = Path.Combine(dir, "Viewer");
            if (File.Exists(Path.Combine(candidate, "lab.html")))
            {
                Console.WriteLine($"serving Viewer/ from {candidate} (edit and refresh)");
                return _viewer = candidate;
            }
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
        }
        return _viewer = null;
    }

    private static void Send(HttpListenerContext context, int status, string type, byte[] body)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = type;
        context.Response.ContentLength64 = body.Length;
        context.Response.OutputStream.Write(body, 0, body.Length);
        context.Response.OutputStream.Close();
    }

    private static void TrySend(HttpListenerContext context, int status, string type, byte[] body)
    {
        try { Send(context, status, type, body); }
        catch (Exception) { /* the client hung up; nothing useful to do */ }
    }
}
