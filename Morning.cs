// Build with the .NET Framework compiler via setup.ps1. Only the service reads the key.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

sealed class Morning : ServiceBase
{
    const string Name = "MorningCli";
    const string Api = "https://api.greeninvoice.co.il/api/v1";
    const string Auth = "https://api.morning.co/idp/v1/oauth/token";
    const int MaxBody = 1024 * 1024;
    static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    static readonly HttpClient Http = new HttpClient(new HttpClientHandler {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        CheckCertificateRevocationList = true
    }) { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 32 * MaxBody };

    const string Docs = "https://developers.morning.co/";
    const string CacheHost = "cache.greeninvoice.co.il";
    static readonly string KeyFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "private", "key.bin");
    string token;
    DateTime refreshAt;
    NamedPipeServerStream pipe;

    class RequestError : Exception
    {
        public RequestError(string message) : base(message) {}
    }

    static string Send(HttpMethod method, string url, string body, string bearer)
    {
        using (var request = new HttpRequestMessage(method, url))
        {
            if (body != null) request.Content = new StringContent(body, Utf8, "application/json");
            if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using (var response = Http.SendAsync(request).GetAwaiter().GetResult())
            {
                if (url == Auth && !response.IsSuccessStatusCode)
                    throw new RequestError("Authentication returned HTTP " + (int)response.StatusCode);
                string payload = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (bearer != null) payload = payload.Replace(bearer, "[redacted]");
                if (!response.IsSuccessStatusCode)
                    throw new RequestError("Morning API returned HTTP " + (int)response.StatusCode + "\n" + payload);
                return payload;
            }
        }
    }

    static string Authenticate(string credentials)
    {
        var result = Json.Deserialize<Dictionary<string, object>>(Send(HttpMethod.Post, Auth, credentials, null));
        var value = result["accessToken"] as string;
        if (String.IsNullOrWhiteSpace(value)) throw new RequestError("Missing access token.");
        return value;
    }

    static string Prompt(string label)
    {
        Console.Write(label + " (hidden): ");
        var input = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace && input.Length > 0) input.Length--;
            if (!Char.IsControl(key.KeyChar)) input.Append(key.KeyChar);
        }
        Console.WriteLine();
        if (input.Length == 0) throw new RequestError("Both fields are required.");
        return input.ToString();
    }

    static void Configure()
    {
        if (Console.IsInputRedirected || !new WindowsPrincipal(WindowsIdentity.GetCurrent())
            .IsInRole(WindowsBuiltInRole.Administrator))
            throw new RequestError("Run setup.ps1 in an administrator terminal.");
        string payload = Json.Serialize(new {
            grant_type = "client_credentials",
            client_id = Prompt("Morning API key ID"),
            client_secret = Prompt("Morning API secret")
        });
        Authenticate(payload);
        // The private directory ACL isolates the machine-protected blob from normal users.
        var encrypted = ProtectedData.Protect(Utf8.GetBytes(payload), null, DataProtectionScope.LocalMachine);
        File.WriteAllBytes(KeyFile + ".new", encrypted);
        if (File.Exists(KeyFile)) File.Replace(KeyFile + ".new", KeyFile, null);
        else File.Move(KeyFile + ".new", KeyFile);
    }

    // Restrict credential destinations, leaving API paths and request schemas to Morning.
    static Uri Destination(string path)
    {
        Uri uri;
        string url = path.StartsWith("/", StringComparison.Ordinal) ? Api + path : path;
        if (!Uri.TryCreate(url, UriKind.Absolute, out uri) || uri.Scheme != "https" ||
            !uri.IsDefaultPort || uri.UserInfo != "" || uri.Fragment != "" ||
            (uri.Host != "api.greeninvoice.co.il" && uri.Host != "api.morning.co" && uri.Host != CacheHost))
            throw new RequestError("Use a /path or an HTTPS Morning production API URL.");
        return uri;
    }

    string Execute(string method, string path, string body)
    {
        bool status = method == "status" && path == "" && body == "";
        Uri destination = null;
        HttpMethod verb = null;
        if (!status)
        {
            destination = Destination(path);
            verb = new HttpMethod(method);
            if (verb == HttpMethod.Trace || method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                throw new RequestError("Unsupported HTTP method.");
            if (body.Length == 0) body = null;
            if (destination.Host == CacheHost) return Send(verb, destination.AbsoluteUri, body, null);
        }


        if (token == null || DateTime.UtcNow >= refreshAt)
        {
            var encrypted = File.ReadAllBytes(KeyFile);
            var bytes = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.LocalMachine);
            try { token = Authenticate(Utf8.GetString(bytes)); }
            finally { Array.Clear(bytes, 0, bytes.Length); }
            refreshAt = DateTime.UtcNow.AddMinutes(55);
        }
        if (status) return "{\"authenticated\":true}";
        try { return Send(verb, destination.AbsoluteUri, body, token); }
        catch (RequestError) { token = null; throw; }
        catch (Exception)
        {
            throw new RequestError("Request outcome unknown. Check Morning before retrying a write.");
        }
    }


    // A single local client at a time. Bound request size and idle time, including malformed frames.
    static string ReadField(Stream input, int limit)
    {
        var reader = new BinaryReader(input, Utf8, true);
        int length = reader.ReadInt32();
        if (length < 0 || length > limit) throw new RequestError("Request too large.");
        var data = reader.ReadBytes(length);
        if (data.Length != length) throw new EndOfStreamException();
        return Utf8.GetString(data);
    }

    void Serve()
    {
        while (true)
        {
            try
            {
                pipe.WaitForConnection();
                using (var timeout = new Timer(delegate {
                    try { pipe.Disconnect(); } catch (Exception) {}
                }, null, 90000, Timeout.Infinite))
                {
                    var writer = new BinaryWriter(pipe, Utf8, true);
                    string result;
                    bool ok = false;
                    try
                    {
                        result = Execute(ReadField(pipe, 32), ReadField(pipe, 16384), ReadField(pipe, MaxBody));
                        ok = true;
                    }
                    catch (RequestError e) { result = e.Message; }
                    catch (Exception) { result = "Request failed. Check JSON, credentials and network access."; }
                    writer.Write(ok);
                    writer.Write(result);
                    pipe.WaitForPipeDrain();
                }
            }
            catch (ObjectDisposedException) { return; }
            catch (IOException) {}
            catch (InvalidOperationException) {}
            finally
            {
                try { pipe.Disconnect(); }
                catch (InvalidOperationException) {}
                catch (IOException) {}
            }
        }
    }

    protected override void OnStart(string[] args)
    {
        var acl = new PipeSecurity();
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User,
            PipeAccessRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(userSid),
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        pipe = new NamedPipeServerStream(Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.None, 0, 0, acl);
        new Thread(Serve) { IsBackground = true }.Start();
    }

    readonly string userSid;
    Morning(string sid) { ServiceName = Name; userSid = sid; }
    protected override void OnStop() { pipe.Dispose(); }

    static int Call(string method, string path, string body)
    {
        using (var client = new NamedPipeClientStream(".", Name,
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, PipeOptions.None,
            TokenImpersonationLevel.Anonymous, HandleInheritability.None))
        {
            client.Connect(3000);
            var writer = new BinaryWriter(client, Utf8, true);
            foreach (string field in new[] { method, path, body })
            {
                byte[] bytes = Utf8.GetBytes(field);
                writer.Write(bytes.Length);
                writer.Write(bytes);
            }
            var reader = new BinaryReader(client, Utf8, true);
            bool ok = reader.ReadBoolean();
            (ok ? Console.Out : Console.Error).WriteLine(reader.ReadString());
            return ok ? 0 : 1;
        }
    }

    static int Main(string[] args)
    {
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        if (args.Length == 2 && args[0] == "--service")
        {
            ServiceBase.Run(new Morning(args[1]));
            return 0;
        }
        Console.OutputEncoding = Utf8;
        try
        {
            if (args.Length == 1 && args[0] == "--configure")
            {
                Configure();
                return 0;
            }
            if (args.Length == 1 && args[0] == "status") return Call("status", "", "");
            if (args.Length == 2 || args.Length == 3)
            {
                string body = args.Length == 3 ? args[2] : "";
                if (body == "-") body = new StreamReader(Console.OpenStandardInput(), Utf8).ReadToEnd();
                if (Utf8.GetByteCount(body) > MaxBody) throw new RequestError("Maximum body size is 1 MiB.");
                return Call(args[0].ToUpperInvariant(), args[1], body);
            }
            Console.WriteLine("morning status | METHOD /path [JSON or - for UTF-8 stdin]");
            Console.WriteLine("Production base: " + Api + " (or supply a full Morning API URL)");
            Console.WriteLine("Requests run immediately, including writes. API docs: " + Docs);
            return args.Length == 1 && args[0] == "--help" ? 0 : 2;
        }
        catch (RequestError e) { Console.Error.WriteLine(e.Message); }
        catch (Exception) { Console.Error.WriteLine("Morning failed. Check service setup and connectivity."); }
        return 1;
    }
}
