using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace ProxyZapret
{
    internal sealed class CoreRelease
    {
        public string version { get; set; }
        public string url { get; set; }
        public string sha256 { get; set; }
        public string exeSha256 { get; set; }
        public string minAppVersion { get; set; }
        public string maxAppVersion { get; set; }
    }

    internal sealed class CoreUpdateState
    {
        public CoreRelease pending { get; set; }
        public CoreRelease active { get; set; }
        public CoreRelease previous { get; set; }
        public List<string> rejected { get; set; }
    }

    // Only a release approved by the application's HTTPS update channel is eligible.
    // Downloading/checking never starts a TUN or changes the running process.
    internal sealed class CoreUpdates
    {
        private readonly string root, bundled, appVersion;
        private readonly Func<string, string, string, bool> probe;
        private readonly object sync = new object();
        private JavaScriptSerializer json { get { return new JavaScriptSerializer(); } }
        private bool queued;
        public CoreUpdates(string runtime, string bundledPath, string version, Func<string,string,string,bool> check = null)
        {
            root=Path.Combine(runtime,"core-updates");bundled=bundledPath;appVersion=version;
            probe=check ?? Probe;
        }
        private static Version Stable(string value)
        {
            if(value==null || !Regex.IsMatch(value,@"^\d+\.\d+\.\d+$")) throw new InvalidDataException("Stable core version required.");
            return new Version(value);
        }
        private void Validate(CoreRelease release)
        {
            if(release==null) throw new InvalidDataException("Core release missing.");
            Stable(release.version);
            var current=Stable(appVersion);
            if(current < Stable(release.minAppVersion) || current > Stable(release.maxAppVersion)) throw new InvalidDataException("Core release is not approved for this application version.");
            if(!Regex.IsMatch(release.sha256 ?? "", "^[a-fA-F0-9]{64}$") || !Regex.IsMatch(release.exeSha256 ?? "", "^[a-fA-F0-9]{64}$")) throw new InvalidDataException("Core checksums missing.");
            string expected="https://github.com/SagerNet/sing-box/releases/download/v"+release.version+"/sing-box-"+release.version+"-windows-amd64.zip";
            if(!String.Equals(expected,release.url,StringComparison.Ordinal)) throw new InvalidDataException("Unexpected core release origin or architecture.");
        }
        private static string Hash(string file)
        {
            using(var stream=File.OpenRead(file)) using(var hash=SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }
        private string Binary(CoreRelease release) { Validate(release);return Path.Combine(root,release.version+"-"+release.exeSha256.ToLowerInvariant(),"sing-box.exe"); }
        private string StatePath { get { return Path.Combine(root,"state.json"); } }
        private CoreUpdateState Load()
        {
            try { var state=json.Deserialize<CoreUpdateState>(File.ReadAllText(StatePath));if(state!=null) { if(state.rejected==null) state.rejected=new List<string>();return state; } } catch { }
            return new CoreUpdateState { rejected=new List<string>() };
        }
        private void Save(CoreUpdateState state)
        {
            Directory.CreateDirectory(root);
            string temporary=StatePath+"."+Guid.NewGuid().ToString("N")+".tmp";
            try {
                File.WriteAllText(temporary,json.Serialize(state),new UTF8Encoding(false));
                if(File.Exists(StatePath)) File.Replace(temporary,StatePath,null); else File.Move(temporary,StatePath);
            } finally { if(File.Exists(temporary)) File.Delete(temporary); }
        }
        public void Stage(CoreRelease release, string archive)
        {
            lock(sync) {
                Validate(release);
                if(!String.Equals(Hash(archive),release.sha256,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Core archive checksum mismatch.");
                var state=Load();
                if(state.rejected.Contains(release.exeSha256.ToLowerInvariant())) return;
                if(state.active!=null && Stable(release.version)<=Stable(state.active.version)) return;
                string target=Binary(release);
                if(!File.Exists(target)) {
                    Directory.CreateDirectory(root);
                    string temporary=Path.Combine(root,"stage-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(temporary);
                    try {
                        string output=Path.Combine(temporary,"sing-box.exe");
                        using(var zip=ZipFile.OpenRead(archive)) {
                            ZipArchiveEntry binary=null;
                            foreach(var entry in zip.Entries) if(entry.FullName.EndsWith("/sing-box.exe",StringComparison.Ordinal) || entry.FullName=="sing-box.exe") {
                                if(binary!=null) throw new InvalidDataException("Duplicate core executable.");binary=entry;
                            }
                            if(binary==null || binary.Length<1 || binary.Length>256L*1024*1024) throw new InvalidDataException("Invalid core package.");
                            using(var input=binary.Open()) using(var file=File.Create(output)) input.CopyTo(file);
                        }
                        if(!String.Equals(Hash(output),release.exeSha256,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Core executable checksum mismatch.");
                        if(!probe(output,"version",release.version)) throw new InvalidDataException("Core version verification failed.");
                        Directory.Move(temporary,Path.GetDirectoryName(target));
                    } finally { if(Directory.Exists(temporary)) Directory.Delete(temporary,true); }
                }
                if(!String.Equals(Hash(target),release.exeSha256,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Cached core checksum mismatch.");
                state.pending=release;Save(state);
            }
        }
        public string Select(string config)
        {
            lock(sync) {
                var state=Load();
                foreach(var release in new[] {state.pending,state.active,state.previous}) {
                    if(release==null || state.rejected.Contains((release.exeSha256 ?? "").ToLowerInvariant())) continue;
                    try {
                        string path=Binary(release);
                        if(String.Equals(Hash(path),release.exeSha256,StringComparison.OrdinalIgnoreCase) && probe(path,"version",release.version) && probe(path,"check",config)) return path;
                    } catch { }
                    state.rejected.Add((release.exeSha256 ?? "").ToLowerInvariant());Save(state);
                }
                return bundled;
            }
        }
        public void Confirm(string path)
        {
            lock(sync) {
                var state=Load();
                if(state.pending!=null && String.Equals(Binary(state.pending),path,StringComparison.OrdinalIgnoreCase)) {
                    state.previous=state.active;state.active=state.pending;state.pending=null;Save(state);
                }
            }
        }
        public void Reject(string path)
        {
            lock(sync) {
                var state=Load();
                foreach(var release in new[] {state.pending,state.active,state.previous}) if(release!=null && String.Equals(Binary(release),path,StringComparison.OrdinalIgnoreCase)) {
                    string digest=release.exeSha256.ToLowerInvariant();if(!state.rejected.Contains(digest)) state.rejected.Add(digest);
                }
                Save(state);
            }
        }
        public void Queue(string manifestUrl, Action<string> status)
        {
            lock(sync) { if(queued || String.IsNullOrWhiteSpace(manifestUrl)) return;queued=true; }
            ThreadPool.QueueUserWorkItem(delegate {
                string temporary=null;
                try {
                    Directory.CreateDirectory(root);
                    string stamp=Path.Combine(root,"last-check");
                    if(File.Exists(stamp) && DateTime.UtcNow-File.GetLastWriteTimeUtc(stamp)<TimeSpan.FromHours(12)) return;
                    File.WriteAllText(stamp,DateTime.UtcNow.ToString("o"));
                    var envelope=json.Deserialize<Dictionary<string,object>>(Encoding.UTF8.GetString(Download(manifestUrl,1024*1024)));
                    object raw;if(envelope==null || !envelope.TryGetValue("core",out raw)) return;
                    var release=json.Deserialize<CoreRelease>(json.Serialize(raw));Validate(release);
                    temporary=Path.Combine(root,Guid.NewGuid().ToString("N")+".zip");
                    File.WriteAllBytes(temporary,Download(release.url,128*1024*1024));
                    Stage(release,temporary);
                    status("Core update checked; compatible staged versions apply on next connection.");
                } catch { status("Core update unavailable or rejected; current core retained."); }
                finally { try { if(temporary!=null && File.Exists(temporary)) File.Delete(temporary); } catch { } }
            });
        }
        private static byte[] Download(string url, int limit)
        {
            for(int redirect=0;redirect<6;redirect++) {
                var uri=new Uri(url);if(uri.Scheme!="https") throw new InvalidDataException("HTTPS required.");
                var request=(HttpWebRequest)WebRequest.Create(uri);request.AllowAutoRedirect=false;request.Timeout=30000;request.ReadWriteTimeout=30000;request.UserAgent="ProxyZapret-CoreUpdater";
                using(var response=(HttpWebResponse)request.GetResponse()) {
                    if((int)response.StatusCode>=300 && (int)response.StatusCode<400) { url=new Uri(uri,response.Headers["Location"]).AbsoluteUri;continue; }
                    if(response.StatusCode!=HttpStatusCode.OK || response.ContentLength>limit) throw new InvalidDataException("Core download rejected.");
                    using(var input=response.GetResponseStream()) using(var output=new MemoryStream()) {
                        var buffer=new byte[65536];int count;
                        while((count=input.Read(buffer,0,buffer.Length))>0) {if(output.Length+count>limit) throw new InvalidDataException("Core download too large.");output.Write(buffer,0,count);}
                        return output.ToArray();
                    }
                }
            }
            throw new InvalidDataException("Too many redirects.");
        }
        private static bool Probe(string exe, string command, string value)
        {
            var info=new ProcessStartInfo(exe,command=="version" ? "version" : "check -c \""+value+"\"") {UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
            using(var process=new Process {StartInfo=info}) {
                var output=new StringBuilder();object gate=new object();
                process.OutputDataReceived+=delegate(object sender,DataReceivedEventArgs args){lock(gate) {if(args.Data!=null && output.Length<4096) output.AppendLine(args.Data);}};
                process.ErrorDataReceived+=delegate { };
                process.Start();process.BeginOutputReadLine();process.BeginErrorReadLine();
                if(!process.WaitForExit(15000)) {process.Kill();process.WaitForExit(3000);return false;}
                process.WaitForExit();
                lock(gate) return process.ExitCode==0 && (command!="version" || Regex.IsMatch(output.ToString(),"(?m)^sing-box version "+Regex.Escape(value)+"\\r?$"));
            }
        }
    }
}
