using System;
using System.Linq;
using System.Reflection;
using System.IO;
class ProxyOnlyReleaseTests
{
    static int Main(string[] args)
    {
        try {
            var assembly=Assembly.LoadFrom(args[0]);
            if(assembly.GetTypes().Any(type=>type.Name.IndexOf("Zapret",StringComparison.OrdinalIgnoreCase)>=0))throw new Exception("Release includes experimental Zapret types");
            var mode=assembly.GetType("ProxyZapret.ConnectionMode");
            if(mode==null || Enum.GetNames(mode).Length!=1 || Enum.GetNames(mode)[0]!="Proxy")throw new Exception("Release exposes experimental connection mode");
            if(assembly.GetType("ProxyZapret.ModeSelector")!=null)throw new Exception("Release includes experimental mode selector");
            var controller=assembly.GetType("ProxyZapret.ClientController");
            if(controller.GetMethods(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance).Any(method=>method.Name.IndexOf("Zapret",StringComparison.OrdinalIgnoreCase)>=0))throw new Exception("Release retains experimental entry points");
            var update=assembly.GetType("ProxyZapret.UpdateManager");
            string expected=args.Length>1 ? args[1] : "0.5.6";
            if((string)update.GetProperty("Version",BindingFlags.Public|BindingFlags.Static).GetValue(null,null)!=expected)throw new Exception("Wrong application version");
            var temporary=Path.Combine(Path.GetTempPath(),"proxy-data-"+Guid.NewGuid().ToString("N"));
            try {
                Directory.CreateDirectory(Path.Combine(temporary,"config"));
                var rules=Path.Combine(temporary,"config","routing-rules.json");
                File.WriteAllText(rules,"{}");
                var ready=update.GetMethod("IsDataPayloadReady",BindingFlags.NonPublic|BindingFlags.Static);
                if((bool)ready.Invoke(null,new object[]{temporary}))throw new Exception("Stale routing data must trigger refresh after executable update");
                File.Copy(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[0])),"config","routing-rules.json"),rules,true);
                if(!(bool)ready.Invoke(null,new object[]{temporary}))throw new Exception("Matching release routing data must be accepted");
                Console.WriteLine("PASS: stale routing data rejected and exact release data accepted");
            }finally{if(Directory.Exists(temporary))Directory.Delete(temporary,true);}
            Console.WriteLine("PASS: "+expected+" contains only Proxy mode and no experimental engine, selector or entry points");return 0;
        }catch(Exception error){Console.Error.WriteLine(error);return 1;}
    }
}
