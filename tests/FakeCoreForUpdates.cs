using System;
using System.IO;
class FakeCoreForUpdates
{
    static int Main(string[] args)
    {
        if(args.Length==1 && args[0]=="version") { Console.WriteLine("sing-box version 1.14.0");return 0; }
        if(args.Length==3 && args[0]=="check" && args[1]=="-c") return File.Exists(args[2]+".reject") ? 1 : 0;
        return 1;
    }
}
