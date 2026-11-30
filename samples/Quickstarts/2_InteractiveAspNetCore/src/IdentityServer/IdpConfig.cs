using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Serilog;

namespace IdentityServer
{
    // Operator config (idp.ini, falling back to idp.conf, in the working dir):
    // listen URL, client redirect URIs, per-user accounts:
    //   [users.oscardoc]
    //   password = aaaa
    //   given_name = Oscar
    // Values override the hardcoded defaults; a missing file or key keeps
    // today's behavior.
    public class IdpConfig
    {
        public static IdpConfig Current { get; internal set; } =
            new IdpConfig(null, Array.Empty<string>(), Array.Empty<string>(),
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase), null);

        public string ServerUrl { get; }
        public IReadOnlyList<string> RedirectUris { get; }
        public IReadOnlyList<string> PostLogoutRedirectUris { get; }
        public IReadOnlyDictionary<string, string> Users { get; }
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> UserClaims { get; }
        public string SourceFile { get; }

        private IdpConfig(string serverUrl, IReadOnlyList<string> redirectUris,
            IReadOnlyList<string> postLogoutRedirectUris, IReadOnlyDictionary<string, string> users,
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> userClaims, string sourceFile)
        {
            ServerUrl = serverUrl;
            RedirectUris = redirectUris;
            PostLogoutRedirectUris = postLogoutRedirectUris;
            Users = users;
            UserClaims = userClaims;
            SourceFile = sourceFile;
        }

        public static IdpConfig Load()
        {
            var dir = Directory.GetCurrentDirectory();
            foreach (var name in new[] { "idp.ini", "idp.conf" })
            {
                var path = Path.Combine(dir, name);
                if (File.Exists(path))
                    return Parse(File.ReadAllText(path), name);
            }
            return new IdpConfig(null, Array.Empty<string>(), Array.Empty<string>(),
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase), null);
        }

        public static IdpConfig Parse(string text, string source)
        {
            var redirect = new List<string>();
            var postLogout = new List<string>();
            var users = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var claims = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            string serverUrl = null;
            string section = null;
            string user = null;

            var lines = text.Replace("\r\n", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (line.Length == 0 || line.StartsWith(";") || line.StartsWith("#")) continue;

                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    section = line.Substring(1, line.Length - 2).Trim().ToLowerInvariant();
                    user = null;
                    if (section.StartsWith("users."))
                    {
                        user = section.Substring("users.".Length);
                        if (user.Length == 0)
                            throw new FormatException($"{source}: line {i + 1}: expected [users.<username>]");
                    }
                    else if (section != "server" && section != "redirect_uris" &&
                        section != "post_logout_redirect_uris")
                        throw new FormatException($"{source}: line {i + 1}: unknown section [{section}]");
                    continue;
                }

                var eq = line.IndexOf('=');
                if (eq <= 0)
                    throw new FormatException($"{source}: line {i + 1}: expected 'key = value'");
                var key = line.Substring(0, eq).Trim().ToLowerInvariant();
                var value = line.Substring(eq + 1).Trim();
                if (value.Length == 0)
                    throw new FormatException($"{source}: line {i + 1}: empty value for '{key}'");

                // Per-user section: password = ... or <claim> = value.
                if (user != null)
                {
                    if (key == "password")
                    {
                        users[user] = value;
                    }
                    else
                    {
                        if (!claims.TryGetValue(user, out var uc))
                            claims[user] = uc = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        uc[key] = value;
                    }
                    continue;
                }

                switch (section)
                {
                    case "server":
                        if (key != "url") throw new FormatException($"{source}: line {i + 1}: unknown key '{key}'");
                        serverUrl = value;
                        break;
                    case "redirect_uris":
                        if (key != "url") throw new FormatException($"{source}: line {i + 1}: expected 'url = <uri>'");
                        redirect.Add(value);
                        break;
                    case "post_logout_redirect_uris":
                        if (key != "url") throw new FormatException($"{source}: line {i + 1}: expected 'url = <uri>'");
                        postLogout.Add(value);
                        break;
                    default:
                        throw new FormatException($"{source}: line {i + 1}: key before any [section]");
                }
            }

            return new IdpConfig(serverUrl, redirect, postLogout, users,
                claims.ToDictionary(kv => kv.Key, kv => (IReadOnlyDictionary<string, string>)kv.Value), source);
        }
    }

    // Hot reload: polls idp.ini/idp.conf every 2 s and re-parses on change
    // (FileSystemWatcher/inotify does not fire on Docker bind mounts).
    // Users/claims/redirect URIs apply immediately (Config and TestUsers read
    // Current on every access); a listen URL change needs a restart.
    public sealed class IdpConfigPoller
    {
        private static readonly string[] Names = { "idp.ini", "idp.conf" };
        private readonly string _dir;
        private readonly DateTime[] _seenTime = { DateTime.MinValue, DateTime.MinValue };
        private readonly long[] _seenLength = { -1, -1 };
        private readonly Timer _timer;

        public IdpConfigPoller(string dir)
        {
            _dir = dir;
            for (int i = 0; i < Names.Length; i++)
                Snapshot(i); // don't "reload" the file that was just loaded at startup
            _timer = new Timer(_ => Poll(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        }

        private void Snapshot(int i)
        {
            var path = Path.Combine(_dir, Names[i]);
            if (!File.Exists(path)) return;
            _seenTime[i] = File.GetLastWriteTimeUtc(path);
            _seenLength[i] = new FileInfo(path).Length;
        }

        private void Poll()
        {
            for (int i = 0; i < Names.Length; i++)
            {
                var path = Path.Combine(_dir, Names[i]);
                if (!File.Exists(path)) continue;
                var time = File.GetLastWriteTimeUtc(path);
                var length = new FileInfo(path).Length;
                if (time == _seenTime[i] && length == _seenLength[i]) continue;
                _seenTime[i] = time;
                _seenLength[i] = length;
                Reload();
                break; // idp.ini wins; one reload per tick is enough
            }
        }

        private void Reload()
        {
            try
            {
                var previous = IdpConfig.Current;
                IdpConfig.Current = IdpConfig.Load();
                TestUsers.Refresh();
                Config.Refresh();
                if (!string.Equals(previous.ServerUrl, IdpConfig.Current.ServerUrl, StringComparison.Ordinal))
                    Log.Warning("idp config: listen URL changed to {Url} - restart required to take effect",
                        IdpConfig.Current.ServerUrl ?? "(default)");
                Log.Information("idp config reloaded from {File}: {Users} users, {Redirects} redirect URIs",
                    IdpConfig.Current.SourceFile ?? "(none)", IdpConfig.Current.Users.Count, IdpConfig.Current.RedirectUris.Count);
            }
            catch (Exception ex)
            {
                // Bad edit must not kill a running IdP: keep the previous config.
                Log.Error(ex, "idp config reload failed - keeping previous config");
            }
        }
    }
}
