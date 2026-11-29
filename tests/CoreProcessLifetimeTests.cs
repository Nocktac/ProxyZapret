using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
class CoreProcessLifetimeTests
{
    static int Main(string[] args)
    {
        if(args[0]=="--sleeper"){Thread.Sleep(30000);return 0;}
        if(args[0]=="--owner"){
            using(var child=Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,"--sleeper"){UseShellExecute=false,CreateNoWindow=true})){
                try {
                    Assembly.LoadFrom(args[1]).GetType("ProxyZapret.CoreProcessLifetime").GetMethod("Attach").Invoke(null,new object[]{child});
                    Console.WriteLine(child.Id);Console.Out.Flush();Thread.Sleep(30000);return 0;
                }catch{if(!child.HasExited)child.Kill();throw;}
            }
        }
        Process owned=null;
        try {
            var info=new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,"--owner \""+args[0]+"\""){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true};
            using(var owner=Process.Start(info)){
                try {
                    var line=owner.StandardOutput.ReadLine();int id;
                    if(!Int32.TryParse(line,out id))throw new Exception("Owner did not attach fixture process");
                    owned=Process.GetProcessById(id);owner.Kill();
                    if(!owner.WaitForExit(3000) || !owned.WaitForExit(3000))throw new Exception("Owned child survived owner termination");
                    Console.WriteLine("PASS: abrupt application termination kills only its owned core process");return 0;
                }finally{if(!owner.HasExited){owner.Kill();owner.WaitForExit(3000);}}
            }
        }catch(Exception error){Console.Error.WriteLine(error);return 1;}
        finally{if(owned!=null){if(!owned.HasExited){owned.Kill();owned.WaitForExit(3000);}owned.Dispose();}}
    }
}
