using System;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
class ReleaseChecks
{
    [STAThread]
    static int Main(string[] args)
    {
        try {
            System.Net.ServicePointManager.SecurityProtocol=System.Net.SecurityProtocolType.Tls12;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var assembly=Assembly.LoadFrom(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"ProxyZapret.exe"));
            var controller=assembly.GetType("ProxyZapret.ClientController");
            if(args[0]=="snapshot"){
                var instance=Activator.CreateInstance(controller,true);
                using(var form=(Form)Activator.CreateInstance(assembly.GetType("ProxyZapret.MainForm"),new[]{instance})){
                    form.Show();Application.DoEvents();
                    using(var bitmap=new Bitmap(form.Width,form.Height)){form.DrawToBitmap(bitmap,new Rectangle(0,0,form.Width,form.Height));bitmap.Save(args[1]);}
                }
            }else{
                controller.GetMethod(args[0],BindingFlags.Public|BindingFlags.Static).Invoke(null,null);
            }
            Console.WriteLine("PASS: "+args[0]);return 0;
        }catch(Exception error){Console.Error.WriteLine(error);return 1;}
    }
}
