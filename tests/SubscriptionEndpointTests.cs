using System;
using System.Linq;
using System.Net;
using System.Reflection;

class SubscriptionEndpointTests
{
    static int checks;
    static void Check(bool ok,string label) { if(!ok)throw new Exception(label);checks++;Console.WriteLine("PASS: "+label); }
    static int Main(string[] args)
    {
        try {
            var assembly=Assembly.LoadFrom(args[0]);
            var type=assembly.GetType("ProxyZapret.SubscriptionTransport");
            Check(type!=null,"subscription port fallback is implemented");
            var candidates=type.GetMethod("Candidates",BindingFlags.Static|BindingFlags.Public);
            var download=type.GetMethod("DownloadString",BindingFlags.Static|BindingFlags.Public);
            Func<string,string[]> urls=url=>(string[])candidates.Invoke(null,new object[]{url});
            var list=urls("https://example.com/sub/fixture?format=json");
            Check(list.Length==2 && new Uri(list[0]).Port==443 && new Uri(list[1]).Port==7443,"443 remains primary and 7443 is reserved");
            Check(list.All(url=>new Uri(url).Host=="example.com" && new Uri(url).PathAndQuery=="/sub/fixture?format=json"),"fallback preserves host, token path and query");
            Check(urls("https://example.com:8443/sub/fixture").Length==1,"explicit nonstandard port is not rewritten");
            int attempts=0;
            Func<string,string> healthy=url=>{attempts++;return "healthy";};
            Check((string)download.Invoke(null,new object[]{list[0],healthy})=="healthy" && attempts==1,"successful primary never contacts backup");
            attempts=0;
            Func<string,string> broken=url=>{attempts++;if(new Uri(url).Port==443)throw new WebException("fixture timeout",WebExceptionStatus.Timeout);return "backup";};
            Check((string)download.Invoke(null,new object[]{list[0],broken})=="backup" && attempts==2,"network failure retries backup exactly once");
            attempts=0;
            Func<string,string> bothDown=url=>{attempts++;throw new WebException("fixture failure");};
            bool rejected=false;try{download.Invoke(null,new object[]{list[0],bothDown});}catch(TargetInvocationException e){rejected=e.InnerException is WebException;}
            Check(rejected && attempts==2,"both failures propagate without unbounded retry");
            attempts=0;download.Invoke(null,new object[]{list[0],healthy});
            Check(attempts==1,"next refresh retries primary rather than pinning backup");
            bool bad=false;try{urls("http://example.com/sub/fixture");}catch(TargetInvocationException e){bad=e.InnerException is ArgumentException;}
            Check(bad,"subscription transport requires HTTPS");
            Console.WriteLine(checks+" endpoint checks passed");return 0;
        }catch(Exception error){Console.Error.WriteLine(error);return 1;}
    }
}
