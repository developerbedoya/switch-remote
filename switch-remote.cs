#!/usr/bin/env -S dotnet --
// Moves the git repository in the current directory to another git server.
//
//   ./switch-remote.cs -d github.com [-p|--private | -P|--public]
//   dotnet switch-remote.cs -- -d github.com [-p|--private | -P|--public]
//
// Keep the "--" in the second form: without it, dotnet takes -p and -h as its own options.
//
// 1. Reads the repository name from the current remote (normally "origin").
// 2. Makes sure you are authenticated on the destination, asking if you are not.
// 3. Creates the destination repository if it does not exist: private by default
//    or with -p/--private, public with -P/--public.
// 4. Pushes all local branches and tags. It never force-pushes.
// 5. Only then points the remote at the new server.
//
// Supported destinations: github.com and Gitea/Forgejo servers.

using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

const string Usage = """
    Usage:
      ./switch-remote.cs -d <destination-server> [-p|--private | -P|--public]
      dotnet switch-remote.cs -- -d <destination-server> [-p|--private | -P|--public]

    The "--" is required when running through dotnet. Without it, dotnet takes
    options such as -p and -h as its own.

    Options:
      -d <server>     Destination git server, e.g. github.com (required)
      -p, --private   Create the new repository as private (default)
      -P, --public    Create the new repository as public
      -h, --help      Show this help

    The visibility only applies when the repository is created. An existing
    repository is left as it is.
    """;

try
{
    if (args is ["-h" or "--help"])
    {
        Console.WriteLine(Usage);
        return 0;
    }

    string? destination = null;
    bool? isPrivate = null;
    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "-d" when destination is null && i + 1 < args.Length:
                destination = args[++i];
                break;
            case "-p" or "--private" when isPrivate is not false:
                isPrivate = true;
                break;
            case "-P" or "--public" when isPrivate is not true:
                isPrivate = false;
                break;
            case "-p" or "--private" or "-P" or "--public":
                throw new AppException("Choose either --private or --public, not both.");
            default:
                throw new AppException($"Unexpected argument '{args[i]}'.\n\n{Usage}");
        }
    }
    if (destination is null)
        throw new AppException(Usage);

    await SwitchRemote(ParseServer(destination), isPrivate);
    return 0;
}
catch (AppException e)
{
    Console.Error.WriteLine(e.Message);
}
catch (HttpRequestException e)
{
    Console.Error.WriteLine($"Could not reach the destination server: {e.Message}");
}
catch (TaskCanceledException)
{
    Console.Error.WriteLine("The destination server took too long to answer.");
}
return 1;

static async Task SwitchRemote(Uri server, bool? isPrivate)
{
    // --- Source: the local repository ---
    if (!Exec("git", ["rev-parse", "--git-dir"]).Ok)
        throw new AppException("The current directory is not a git repository.");

    var remotes = Lines(Git("remote"));
    var remote = remotes.Contains("origin") || remotes.Length == 0 ? "origin"
        : remotes.Length == 1 ? remotes[0]
        : throw new AppException($"There is no 'origin', and several other remotes: {string.Join(", ", remotes)}.");
    var oldUrl = remotes.Length == 0 ? null : Git("remote", "get-url", remote);
    var name = RepoName(oldUrl ?? Git("rev-parse", "--show-toplevel"));

    if (oldUrl is not null && RemoteHost(oldUrl) == server.Host)
    {
        Console.WriteLine($"'{remote}' already points to {server.Host}: {oldUrl}");
        return;
    }

    var branches = Lines(Git("for-each-ref", "--format=%(refname:lstrip=2)", "refs/heads"));
    var tags = Lines(Git("for-each-ref", "--format=%(refname:lstrip=2)", "refs/tags"));
    var remoteOnly = Lines(Git("for-each-ref", "--format=%(refname:lstrip=3)", $"refs/remotes/{remote}"))
        .Except(branches).Where(b => b != "HEAD").ToArray();
    var defaultBranch = DefaultBranch(remote, branches);

    // --- Destination: authenticate, then find or create the repository ---
    var isGitHub = server.Host == "github.com";
    var api = new Uri(isGitHub ? "https://api.github.com/" : $"{server.GetLeftPart(UriPartial.Authority)}/api/v1/");

    // Redirects stay off: GitHub redirects renamed repositories, and following one
    // could push into a repository that has a different name.
    using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
    {
        BaseAddress = api,
        Timeout = TimeSpan.FromSeconds(30),
    };
    http.DefaultRequestHeaders.UserAgent.ParseAdd("switch-remote");
    http.DefaultRequestHeaders.Accept.ParseAdd("application/json");

    if (!isGitHub)
        await EnsureGitea(http, server);

    var (login, credential) = await Authenticate(http, server, isGitHub);
    Console.WriteLine($"Authenticated on {server.Host} as {login}.");

    var repo = await FindOrCreateRepo(http, login, name, defaultBranch, isPrivate);
    var (newUrl, gitAuth) = ChooseUrl(repo, credential, PrefersSsh(isGitHub, oldUrl));

    // --- Push first, switch afterwards ---
    if (branches.Length + tags.Length == 0)
    {
        Console.WriteLine("The local repository has no commits, so there is nothing to push.");
    }
    else
    {
        Console.WriteLine($"Pushing {branches.Length} branch(es) and {tags.Length} tag(s) to {newUrl}");
        // The first branch pushed to an empty repository becomes its default branch.
        if (defaultBranch is not null)
            Push(newUrl, gitAuth, $"refs/heads/{defaultBranch}:refs/heads/{defaultBranch}");
        Push(newUrl, gitAuth, "refs/heads/*:refs/heads/*", "refs/tags/*:refs/tags/*");
    }

    if (oldUrl is null)
    {
        Git("remote", "add", remote, newUrl);
    }
    else
    {
        Git("remote", "set-url", remote, newUrl);
        // A separate push URL would keep sending pushes to the old server.
        Exec("git", ["config", "--local", "--unset-all", $"remote.{remote}.pushurl"]);
    }

    if (!Exec("git", [.. gitAuth.Args, "fetch", remote], gitAuth.Env, capture: false).Ok)
        Console.Error.WriteLine($"Warning: the remote was switched, but 'git fetch {remote}' failed.");
    else if (defaultBranch is not null)
        Exec("git", [.. gitAuth.Args, "remote", "set-head", remote, "--auto"], gitAuth.Env);

    Console.WriteLine($"\nDone. '{remote}' now points to {newUrl}");
    if (oldUrl is not null)
        Console.WriteLine($"To undo: git remote set-url {remote} {oldUrl}");
    if (remoteOnly.Length > 0)
        Console.WriteLine($"Not copied, because they have no local branch: {string.Join(", ", remoteOnly)}");
}

// ---------- Authentication ----------

static async Task<(string Login, Credential Credential)> Authenticate(HttpClient http, Uri server, bool isGitHub)
{
    var useGh = isGitHub && Exec("gh", ["--version"]).Ok;

    var credential = useGh ? GhCredential() : StoredCredential(server);
    for (var attempt = 0; ; attempt++)
    {
        if (credential is not null)
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credential.User}:{credential.Secret}")));

            var (status, body) = await Send(http, HttpMethod.Get, "user");
            if (status == HttpStatusCode.OK)
            {
                if (attempt > 0 && !useGh)
                    GitCredential("approve", server, credential); // saved only if a credential helper is configured
                return (Text(body, "login"), credential);
            }
            if (status != HttpStatusCode.Unauthorized)
                throw ApiError("read your user (the token needs permission to read it)", status, body);
            Console.Error.WriteLine($"{server.Host} rejected the credentials.");
        }

        if (attempt == 3)
            throw new AppException("Authentication failed.");
        if (Console.IsInputRedirected)
            throw new AppException($"You are not authenticated on {server.Host}. Run this in an interactive terminal to log in.");

        Console.WriteLine($"You need to authenticate on {server.Host}.");
        if (useGh)
        {
            Exec("gh", ["auth", "login", "--hostname", "github.com"], capture: false);
            credential = GhCredential();
        }
        else
        {
            credential = PromptCredential(server, isGitHub);
        }
    }
}

static Credential? GhCredential()
{
    var result = Exec("gh", ["auth", "token", "--hostname", "github.com"]);
    return result.Ok && result.Output != "" ? new Credential("x-access-token", result.Output) : null;
}

static Credential? StoredCredential(Uri server)
{
    var result = GitCredential("fill", server);
    var fields = Lines(result.Output).Select(l => l.Split('=', 2)).Where(p => p.Length == 2)
        .GroupBy(p => p[0]).ToDictionary(g => g.Key, g => g.Last()[1]);
    return result.Ok && fields.TryGetValue("username", out var user) && fields.TryGetValue("password", out var secret)
        ? new Credential(user, secret)
        : null;
}

static Result GitCredential(string action, Uri server, Credential? credential = null)
{
    var input = $"protocol={server.Scheme}\nhost={server.Authority}\n";
    if (credential is not null)
        input += $"username={credential.User}\npassword={credential.Secret}\n";
    // Ask the credential helpers only; prompting is done by PromptCredential.
    var silent = new Dictionary<string, string>
    {
        ["GIT_TERMINAL_PROMPT"] = "0", ["GIT_ASKPASS"] = "", ["GCM_INTERACTIVE"] = "never",
    };
    return Exec("git", ["credential", action], silent, input: input + "\n");
}

static Credential PromptCredential(Uri server, bool isGitHub)
{
    var tokenPage = isGitHub ? "https://github.com/settings/tokens" : new Uri(server, "/user/settings/applications").ToString();
    Console.WriteLine($"Create an access token at {tokenPage}");
    Console.WriteLine(isGitHub
        ? "It needs the 'repo' scope, plus 'workflow' if you use GitHub Actions."
        : "It needs read and write permission for 'user' and 'repository'.");
    Console.Write("Username: ");
    var user = Console.ReadLine()?.Trim() ?? "";
    Console.Write("Token (hidden): ");
    var secret = new StringBuilder();
    while (Console.ReadKey(intercept: true) is { Key: not ConsoleKey.Enter } key)
    {
        if (key.Key == ConsoleKey.Backspace)
            secret.Length = Math.Max(0, secret.Length - 1);
        else if (!char.IsControl(key.KeyChar))
            secret.Append(key.KeyChar);
    }
    Console.WriteLine();
    return new Credential(user, secret.ToString().Trim());
}

// ---------- Destination server ----------

static async Task EnsureGitea(HttpClient http, Uri server)
{
    var (status, body) = await Send(http, HttpMethod.Get, "version");
    // Servers that require sign-in answer 401 or 403 here.
    var isGitea = status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
        || (status == HttpStatusCode.OK && body?["version"] is not null);
    if (!isGitea)
        throw new AppException($"{server.Host} is not github.com and does not look like a Gitea/Forgejo server.");
}

static async Task<JsonObject> FindOrCreateRepo(
    HttpClient http, string login, string name, string? defaultBranch, bool? isPrivate)
{
    var path = $"repos/{Uri.EscapeDataString(login)}/{Uri.EscapeDataString(name)}";
    var (status, body) = await Send(http, HttpMethod.Get, path);
    if (status == HttpStatusCode.OK && body is not null)
    {
        Console.WriteLine($"Repository {login}/{name} already exists.");
        if (isPrivate is not null && (bool?)body["private"] is { } current && current != isPrivate)
            Console.Error.WriteLine($"Warning: it is {Visibility(current)}, and this app does not change existing repositories.");
        return body;
    }
    // A redirect means the repository was renamed, so the name itself is free.
    if (status != HttpStatusCode.NotFound && (int)status is < 300 or >= 400)
        throw ApiError($"look up {login}/{name}", status, body);

    var makePrivate = isPrivate ?? true;
    var request = new JsonObject { ["name"] = name, ["private"] = makePrivate };
    if (defaultBranch is not null)
        request["default_branch"] = defaultBranch; // used by Gitea, ignored by GitHub
    (status, body) = await Send(http, HttpMethod.Post, "user/repos", request);
    if (status != HttpStatusCode.Created || body is null)
        throw ApiError($"create {login}/{name}", status, body);

    Console.WriteLine($"Created {Visibility(makePrivate)} repository {login}/{name}.");
    return body;
}

static string Visibility(bool isPrivate) => isPrivate ? "private" : "public";

static async Task<(HttpStatusCode Status, JsonObject? Body)> Send(
    HttpClient http, HttpMethod method, string path, JsonObject? content = null)
{
    using var request = new HttpRequestMessage(method, path);
    if (content is not null)
        request.Content = new StringContent(content.ToJsonString(), Encoding.UTF8, "application/json");
    using var response = await http.SendAsync(request);
    var text = await response.Content.ReadAsStringAsync();
    try
    {
        return (response.StatusCode, JsonNode.Parse(text) as JsonObject);
    }
    catch (System.Text.Json.JsonException)
    {
        return (response.StatusCode, null); // e.g. an HTML error page
    }
}

static AppException ApiError(string action, HttpStatusCode status, JsonObject? body) =>
    new($"Could not {action}: HTTP {(int)status} {body?["message"]}");

static string Text(JsonObject? body, string field) =>
    (string?)body?[field] ?? throw new AppException($"Unexpected answer from the server: '{field}' is missing.");

// ---------- Git ----------

static bool PrefersSsh(bool isGitHub, string? oldUrl)
{
    if (isGitHub && Exec("gh", ["config", "get", "git_protocol", "--host", "github.com"]) is { Ok: true, Output: not "" } gh)
        return gh.Output == "ssh";
    return oldUrl is not null && (oldUrl.StartsWith("ssh://") || (!oldUrl.Contains("://") && RemoteHost(oldUrl) != ""));
}

static (string Url, GitAuth Auth) ChooseUrl(JsonObject repo, Credential credential, bool preferSsh)
{
    if (preferSsh)
    {
        var sshUrl = Text(repo, "ssh_url");
        // Not captured, so ssh can ask for a passphrase or to trust the host key.
        if (Exec("git", ["ls-remote", "--heads", sshUrl], capture: false).Ok)
            return (sshUrl, new GitAuth([], []));
        Console.Error.WriteLine("SSH access failed (is your key registered there?). Using HTTPS instead.");
    }

    // Give git the credentials through its environment, so they never reach
    // the command line, the remote URL or the git configuration.
    const string helper = "!f() { test \"$1\" = get && printf 'username=%s\\npassword=%s\\n' \"$SWITCH_REMOTE_USER\" \"$SWITCH_REMOTE_SECRET\"; }; f";
    return (Text(repo, "clone_url"), new GitAuth(
        ["-c", "credential.helper=", "-c", $"credential.helper={helper}"],
        new() { ["SWITCH_REMOTE_USER"] = credential.User, ["SWITCH_REMOTE_SECRET"] = credential.Secret }));
}

static void Push(string url, GitAuth auth, params string[] refspecs)
{
    if (!Exec("git", [.. auth.Args, "push", url, .. refspecs], auth.Env, capture: false).Ok)
        throw new AppException("The push failed, so your remote was NOT changed. Fix the problem above and run this again.");
}

static string? DefaultBranch(string remote, string[] branches)
{
    var remoteHead = Exec("git", ["symbolic-ref", "--quiet", $"refs/remotes/{remote}/HEAD"]).Output
        .Replace($"refs/remotes/{remote}/", "");
    var current = Exec("git", ["symbolic-ref", "--quiet", "--short", "HEAD"]).Output;
    return new[] { remoteHead, current }.FirstOrDefault(branches.Contains) ?? branches.FirstOrDefault();
}

static Uri ParseServer(string value) =>
    Uri.TryCreate(value.Contains("://") ? value : $"https://{value}", UriKind.Absolute, out var uri)
        && uri.Scheme is "https" or "http" && uri.Host != "" && uri.AbsolutePath == "/" && uri.UserInfo == ""
        ? uri
        : throw new AppException($"'{value}' is not a valid server. Use a host name such as github.com.");

// Accepts https://host/owner/name.git, ssh://git@host:22/owner/name.git and git@host:owner/name.git
static string RemoteHost(string url)
{
    if (url.Contains("://"))
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "";
    var colon = url.IndexOf(':');
    // A single letter before the colon is a Windows drive.
    return colon > 1 && !url[..colon].Contains('/') ? url[..colon].Split('@')[^1].ToLowerInvariant() : "";
}

static string RepoName(string url)
{
    var name = url.TrimEnd('/').Split('/', ':')[^1];
    if (name.EndsWith(".git"))
        name = name[..^4];
    return name != "" ? name : throw new AppException($"Could not find the repository name in '{url}'.");
}

static string Git(params string[] args)
{
    var result = Exec("git", args);
    return result.Ok ? result.Output : throw new AppException($"git {args[0]} failed: {result.Error}");
}

static string[] Lines(string text) =>
    text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

// ---------- Processes ----------

static Result Exec(string file, string[] args, Dictionary<string, string>? env = null, string? input = null, bool capture = true)
{
    var info = new ProcessStartInfo(file, args)
    {
        RedirectStandardOutput = capture,
        RedirectStandardError = capture,
        RedirectStandardInput = input is not null,
    };
    foreach (var (key, value) in env ?? [])
        info.Environment[key] = value;

    try
    {
        using var process = Process.Start(info)!;
        if (input is not null)
        {
            process.StandardInput.Write(input);
            process.StandardInput.Close();
        }
        var error = capture ? process.StandardError.ReadToEndAsync() : Task.FromResult("");
        var output = capture ? process.StandardOutput.ReadToEnd() : "";
        process.WaitForExit();
        return new Result(process.ExitCode == 0, output.Trim(), error.Result.Trim());
    }
    catch (Win32Exception) // the program is not installed
    {
        return file == "git" ? throw new AppException("git is not installed.") : new Result(false, "", "not installed");
    }
}

record Result(bool Ok, string Output, string Error);
record Credential(string User, string Secret);
record GitAuth(string[] Args, Dictionary<string, string> Env);
class AppException(string message) : Exception(message);
