using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace ProxyZapret
{
    internal static class SubscriptionRegressionTests
    {
        private const string Empty = "{\"outbounds\":[{\"type\":\"selector\"},{\"type\":\"direct\"}]}";
        private static readonly string Valid = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            "hysteria2://test@first.example:443/?sni=first.example\nhysteria2://test@second.example:443/?sni=second.example"));
        private static int passed;

        private static void Set(object controller, string name, object value)
        {
            typeof(ClientController).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(controller, value);
        }

        private static object Call(object controller, string name, params object[] args)
        {
            try
            {
                return typeof(ClientController).GetMethod(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic)
                    .Invoke(controller, args);
            }
            catch (TargetInvocationException ex) { throw ex.InnerException; }
        }

        private static void Check(bool value, string name)
        {
            if (!value) throw new Exception("FAIL: " + name);
            Console.WriteLine("PASS: " + name);
            passed++;
        }

        private static Dictionary<string, object> Fetch(object controller, string standard, bool allowCached)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Exception failure = null;
            var worker = new Thread(delegate()
            {
                try
                {
                    foreach (var body in new[] { Empty, standard })
                    {
                        using (var client = listener.AcceptTcpClient())
                        using (var stream = client.GetStream())
                        using (var reader = new StreamReader(stream, Encoding.ASCII))
                        {
                            client.ReceiveTimeout = 3000;
                            while (!String.IsNullOrEmpty(reader.ReadLine())) { }
                            var bytes = Encoding.UTF8.GetBytes(body);
                            var header = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: " + bytes.Length + "\r\nConnection: close\r\n\r\n");
                            stream.Write(header, 0, header.Length);
                            stream.Write(bytes, 0, bytes.Length);
                        }
                    }
                }
                catch (Exception ex) { failure = ex; }
            });
            worker.IsBackground = true;
            worker.Start();
            try
            {
                return (Dictionary<string, object>)Call(controller, "LoadSubscription",
                    new Dictionary<string, object> { { "subscriptionUrl", "http://127.0.0.1:" + port + "/subscription" } }, allowCached);
            }
            finally
            {
                var completed = worker.Join(1000);
                listener.Stop();
                worker.Join(3000);
                if (!completed || failure != null) throw new Exception("Subscription fixture did not complete");
            }
        }

        private static int Main()
        {
            var temporary = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "subscription-fixture-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temporary);
            try
            {
                var controller = FormatterServices.GetUninitializedObject(typeof(ClientController));
                Set(controller, "json", new JavaScriptSerializer());
                Set(controller, "preferredUriNodes", new List<Dictionary<string, object>>());
                Check(typeof(ClientController).GetMethod("ParseSubscriptionPayload",BindingFlags.NonPublic|BindingFlags.Instance)!=null,
                    "subscription accepts JSON and URI payloads at the same endpoint");
                var uriPayload=(Dictionary<string,object>)Call(controller,"ParseSubscriptionPayload",Valid);
                Check(((System.Collections.IEnumerable)uriPayload["outbounds"]).Cast<object>().Count()==2,"standard Base64 response becomes usable proxy outbounds");
                var plain=(Dictionary<string,object>)Call(controller,"ParseSubscriptionPayload",Encoding.UTF8.GetString(Convert.FromBase64String(Valid)));
                Check(((System.Collections.IEnumerable)plain["outbounds"]).Cast<object>().Count()==2,"plain URI response becomes usable proxy outbounds");
                var jsonPayload=(Dictionary<string,object>)Call(controller,"ParseSubscriptionPayload",Empty);
                Check(jsonPayload.ContainsKey("outbounds"),"JSON response remains available for standard-subscription fallback");
                bool invalidRejected=false;
                try{Call(controller,"ParseSubscriptionPayload","<html>private-fixture</html>");}
                catch(InvalidOperationException error){invalidRejected=!error.Message.Contains("private-fixture");}
                Check(invalidRejected,"unexpected response is rejected without exposing its contents");
                var jsonPath = Path.Combine(temporary, "subscription.json");
                var standardPath = Path.Combine(temporary, "subscription.base64");
                var statePath = Path.Combine(temporary, "state.json");
                Set(controller, "cachePath", jsonPath);
                Set(controller, "base64CachePath", standardPath);
                Set(controller, "statePath", statePath);
                File.WriteAllText(statePath, "{\"hwid\":\"regression-fixture\"}");
                File.WriteAllText(jsonPath, Empty);
                File.WriteAllText(standardPath, new string('\0', 344));
                Check(!(bool)Call(controller, "TryLoadSubscriptionCache", new object[] { null }), "zero-filled cache rejected");
                var subscription = Fetch(controller, Valid, true);
                Check(((List<Dictionary<string, object>>)Call(controller, "GetManagedNodes", subscription)).Count == 2,
                    "invalid cache triggers fresh download and recovers two Hysteria2 nodes");
                Check(File.ReadAllText(standardPath) == Valid, "fresh valid subscription persisted");
                Check((bool)Call(controller, "TryLoadSubscriptionCache", new object[] { null }), "valid cache accepted");
                var newer = Convert.ToBase64String(Encoding.UTF8.GetBytes("hysteria2://test@new-backup.example:7443/?sni=new-backup.example"));
                var updated = Fetch(controller, newer, true);
                Check(((List<Dictionary<string, object>>)Call(controller, "GetManagedNodes", updated)).Single()["server"].Equals("new-backup.example"),
                    "startup fetches a replacement even when cached profiles are still valid");
                var closed = new TcpListener(IPAddress.Loopback, 0);
                closed.Start();
                var unavailable = "http://127.0.0.1:" + ((IPEndPoint)closed.LocalEndpoint).Port + "/subscription";
                closed.Stop();
                var offlineSettings = new Dictionary<string, object> { { "subscriptionUrl", unavailable } };
                var offline = Call(controller, "LoadSubscription", offlineSettings, true);
                Check(((List<Dictionary<string, object>>)Call(controller, "GetManagedNodes", offline)).Single()["server"].Equals("new-backup.example"),
                    "unavailable endpoint falls back to the last saved profiles");
                File.WriteAllText(standardPath, Valid);
                bool rejectedRefresh = false;
                try { Fetch(controller, "not a subscription", false); }
                catch (InvalidOperationException) { rejectedRefresh = true; }
                Check(rejectedRefresh && File.ReadAllText(standardPath) == Valid, "invalid refresh never promotes stale profiles to fresh");
                File.WriteAllText(jsonPath, "broken json");
                Check((bool)Call(controller, "TryLoadSubscriptionCache", new object[] { null }), "valid URI cache survives corrupt JSON cache");
                File.WriteAllText(standardPath, "broken base64");
                Check(!(bool)Call(controller, "TryLoadSubscriptionCache", new object[] { null }), "both corrupt caches rejected");
                File.WriteAllText(jsonPath, "{\"outbounds\":[null,42,\"bad\"]}");
                Check(!(bool)Call(controller, "TryLoadSubscriptionCache", new object[] { null }), "malformed outbound entries rejected");
                File.WriteAllText(jsonPath, "{}");
                Check(!(bool)Call(controller, "TryLoadSubscriptionCache", new object[] { null }), "missing outbound array rejected");
                File.WriteAllText(jsonPath, "{\"outbounds\":[{\"type\":\"hysteria2\",\"server\":\"example.test\",\"server_port\":443,\"password\":\"test\"}]}");
                Check((bool)Call(controller, "TryLoadSubscriptionCache", new object[] { null }), "valid JSON works without standard cache");
                Call(controller, "SaveSubscriptionCache", standardPath, Valid);
                Check(File.ReadAllText(standardPath) == Valid && Directory.GetFiles(temporary, "*.tmp").Length == 0,
                    "atomic cache replacement leaves no temporary files");
                File.WriteAllText(statePath, new string('\0', 130));
                var recovered = (Dictionary<string, object>)Call(controller, "LoadState");
                Check(Convert.ToString(recovered["hwid"]) == "regression-fixture", "corrupt state restores original identity from backup");
                File.WriteAllText(statePath, "null");
                File.WriteAllText(statePath + ".bak", "broken");
                recovered = (Dictionary<string, object>)Call(controller, "LoadState");
                Guid identity;
                Check(Guid.TryParse(Convert.ToString(recovered["hwid"]), out identity), "unrecoverable state creates a valid identity");
                var reread = (Dictionary<string, object>)Call(controller, "LoadState");
                Check(Convert.ToString(reread["hwid"]) == Convert.ToString(recovered["hwid"]), "recovered identity persists across reads");
                var rulesPath = Path.Combine(temporary, "rules.json");
                File.WriteAllText(rulesPath, "{\"domainSuffixes\":[\"blocked.example\"],\"processNames\":[\"Restricted.exe\"],\"ipCidrs\":[]}");
                Set(controller, "rulesPath", rulesPath);
                Set(controller, "rulesCachePath", Path.Combine(temporary, "rules.db"));
                var settings = new Dictionary<string, object> { { "healthCheckUrl", "https://example.com" }, { "healthCheckInterval", "1m" }, { "healthCheckToleranceMs", 50 } };
                var config = (Dictionary<string, object>)Call(controller, "BuildConfig", settings, new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(jsonPath)));
                var inbound = (Dictionary<string, object>)((object[])config["inbounds"])[0];
                Check(!(bool)inbound["strict_route"], "Windows system DNS must not be blocked outside TUN");
                var route = (Dictionary<string, object>)config["route"];
                Check((string)route["default_domain_resolver"] == "local-dns", "ordinary outbound resolution uses system DNS");
                Check((string)route["final"] == "direct", "unmatched destinations remain direct");
                bool dnsDirect = false;
                foreach (Dictionary<string, object> rule in (System.Collections.IEnumerable)route["rules"])
                {
                    object protocol;
                    if (!rule.TryGetValue("protocol", out protocol) || Convert.ToString(protocol) != "dns") continue;
                    if (Convert.ToString(rule["action"]) == "hijack-dns")
                        Check(rule.ContainsKey("ip_cidr"), "DNS interception is restricted to TUN DNS address");
                    else if (rule.ContainsKey("outbound") && Convert.ToString(rule["outbound"]) == "direct") dnsDirect = true;
                }
                Check(dnsDirect, "ordinary DNS has explicit direct route");
                var proxy = (WebProxy)Call(controller, "CreateReadinessProxy", config);
                var probeRoute = (Dictionary<string, object>)((System.Collections.IList)route["rules"])[0];
                Check(proxy.Address.IsLoopback && proxy.Credentials != null &&
                    (string)probeRoute["outbound"] == "managed-auto", "readiness probe uses authenticated loopback with no direct route");
                int attempts = 0;
                Check((bool)Call(controller, "WaitForProxy", new Func<bool>(() => true),
                    new Func<bool>(() => ++attempts == 2), 3000) && attempts == 2,
                    "readiness retries a failed probe before reporting success");
                attempts = 0;
                Check(!(bool)Call(controller, "WaitForProxy", new Func<bool>(() => false),
                    new Func<bool>(() => { attempts++; return true; }), 3000) && attempts == 0,
                    "an exited core cannot pass readiness");
                Console.WriteLine(passed + " subscription checks passed");
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            finally { Directory.Delete(temporary, true); }
        }
    }
}
