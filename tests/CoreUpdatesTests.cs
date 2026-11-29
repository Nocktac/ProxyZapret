using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using ProxyZapret;
class CoreUpdatesTests
{
    static void Require(bool value, string message) { if (!value) throw new Exception(message); Console.WriteLine("PASS: " + message); }
    static string Hash(string path) { using(var s=File.OpenRead(path)) using(var h=SHA256.Create()) return BitConverter.ToString(h.ComputeHash(s)).Replace("-", "").ToLowerInvariant(); }
    static void Main(string[] args)
    {
        string root=Path.Combine(Path.GetTempPath(),"proxyzapret-core-test-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try {
            string bundled=Path.Combine(root,"bundled.exe");File.WriteAllText(bundled,"bundled");
            string archive=Path.Combine(root,"test.zip");
            using(var zip=ZipFile.Open(archive,ZipArchiveMode.Create)) using(var writer=new StreamWriter(zip.CreateEntry("release/sing-box.exe").Open())) writer.Write("candidate");
            string binary=Path.Combine(root,"candidate.exe"); File.WriteAllText(binary,"candidate");
            var offer=new CoreRelease { version="1.14.0", url="https://github.com/SagerNet/sing-box/releases/download/v1.14.0/sing-box-1.14.0-windows-amd64.zip", sha256=Hash(archive), exeSha256=Hash(binary), minAppVersion="0.6.1", maxAppVersion="0.6.1" };
            bool accepts=true;
            var manager=new CoreUpdates(root,bundled,"0.6.1",delegate(string exe,string command,string config){return accepts;});
            Require(manager.Select("fixture.json")==bundled,"no update preserves bundled core");
            manager.Stage(offer,archive);
            string selected=manager.Select("fixture.json");
            Require(selected!=bundled && File.ReadAllText(selected)=="candidate","verified release selected from isolated directory");
            Require(File.ReadAllText(bundled)=="bundled","bundled executable never overwritten");
            manager.Reject(selected);
            Require(manager.Select("fixture.json")==bundled,"startup rejection quarantines candidate and restores fallback");
            manager.Stage(offer,archive);
            Require(manager.Select("fixture.json")==bundled,"quarantined release is not retried");
            var next=new CoreUpdates(Path.Combine(root,"next"),bundled,"0.6.1",delegate(string e,string c,string p){return accepts;});
            next.Stage(offer,archive);accepts=false;
            Require(next.Select("fixture.json")==bundled,"incompatible configuration falls back before run");
            accepts=true;
            offer.sha256=new string('0',64);
            bool rejected=false;try{next.Stage(offer,archive);}catch{rejected=true;}
            Require(rejected,"archive checksum mismatch rejected");
            offer.sha256=Hash(archive);offer.maxAppVersion="0.5.0";
            rejected=false;try{next.Stage(offer,archive);}catch{rejected=true;}
            Require(rejected,"application compatibility ceiling enforced");
            offer.maxAppVersion="0.6.1";offer.version="../escape";
            rejected=false;try{next.Stage(offer,archive);}catch{rejected=true;}
            Require(rejected,"untrusted version cannot escape update directory");
            offer.version="1.14.0";
            var confirmed=new CoreUpdates(Path.Combine(root,"confirmed"),bundled,"0.6.1",delegate(string e,string c,string p){return true;});
            confirmed.Stage(offer,archive);string first=confirmed.Select("fixture.json");confirmed.Confirm(first);
            var reopened=new CoreUpdates(Path.Combine(root,"confirmed"),bundled,"0.6.1",delegate(string e,string c,string p){return true;});
            Require(reopened.Select("fixture.json")==first,"confirmed version survives application restart");
            offer.version="1.14.1";offer.url=offer.url.Replace("1.14.0","1.14.1");
            // A distinct binary hash distinguishes quarantine identity from the previous release.
            string secondArchive=Path.Combine(root,"second.zip");
            using(var zip=ZipFile.Open(secondArchive,ZipArchiveMode.Create)) using(var writer=new StreamWriter(zip.CreateEntry("release/sing-box.exe").Open())) writer.Write("candidate2");
            File.WriteAllText(binary,"candidate2");offer.sha256=Hash(secondArchive);offer.exeSha256=Hash(binary);
            reopened.Stage(offer,secondArchive);string second=reopened.Select("fixture.json");reopened.Confirm(second);reopened.Reject(second);
            Require(reopened.Select("fixture.json")==first,"failed confirmed upgrade restores previous known version");
            File.WriteAllText(first,"tampered");
            Require(reopened.Select("fixture.json")==bundled,"tampered cached executable is rejected before execution");
            if(args.Length==1) {
                string realArchive=Path.Combine(root,"real.zip");
                using(var zip=ZipFile.Open(realArchive,ZipArchiveMode.Create)) zip.CreateEntryFromFile(args[0],"core/sing-box.exe");
                var realOffer=new CoreRelease {version="1.14.0",url="https://github.com/SagerNet/sing-box/releases/download/v1.14.0/sing-box-1.14.0-windows-amd64.zip",sha256=Hash(realArchive),exeSha256=Hash(args[0]),minAppVersion="0.6.1",maxAppVersion="0.6.1"};
                var actual=new CoreUpdates(Path.Combine(root,"actual"),bundled,"0.6.1");
                actual.Stage(realOffer,realArchive);
                string config=Path.Combine(root,"configuration with spaces.json");File.WriteAllText(config,"{}");
                Require(actual.Select(config)!=bundled,"real child version/check commands accept configuration path with spaces");
                File.WriteAllText(config+".reject","");
                Require(actual.Select(config)==bundled,"real child check failure prevents candidate activation");
            }
        } finally { Directory.Delete(root,true); }
    }
}
