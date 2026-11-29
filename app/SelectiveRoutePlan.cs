using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;

namespace ProxyZapret
{
    // Pure planning only: this type never changes Windows routes, DNS or processes.
    internal sealed class SelectiveRoutePlan
    {
        public ReadOnlyCollection<string> DomainSuffixes { get; private set; }
        public ReadOnlyCollection<string> CaptureNamespaces { get; private set; }
        public ReadOnlyCollection<string> BypassNamespaces { get; private set; }
        public ReadOnlyCollection<string> RouteAddresses { get; private set; }
        public ReadOnlyCollection<string> UnsupportedProcessNames { get; private set; }
        public ReadOnlyCollection<string> UnexpandedRuleSets { get; private set; }
        public bool CanActivate { get; private set; }
        private static readonly string[] ProtectedPrefixes = {
            "0.0.0.0/8","10.0.0.0/8","100.64.0.0/10","127.0.0.0/8","169.254.0.0/16",
            "172.16.0.0/12","192.0.0.0/24","192.0.2.0/24","192.168.0.0/16",
            "198.18.0.0/15","198.51.100.0/24","203.0.113.0/24","224.0.0.0/4","240.0.0.0/4",
            "::/96","::ffff:0:0/96","2001:2::/48","2001:db8::/32","fc00::/7","fe80::/10","ff00::/8"
        };
        private sealed class Prefix
        {
            public byte[] Bytes;
            public int Bits;
            public override string ToString() { return new IPAddress(Bytes).ToString()+"/"+Bits; }
        }
        private static Prefix ParsePrefix(string value)
        {
            string[] parts=(value ?? "").Split('/');int bits;IPAddress address;
            if(parts.Length!=2 || parts[0].Contains("%") || !Int32.TryParse(parts[1],out bits) || !IPAddress.TryParse(parts[0],out address)) throw new ArgumentException("Invalid capture prefix.");
            byte[] bytes=address.GetAddressBytes();
            if(bits<0 || bits>bytes.Length*8 || (bytes.Length==4 && parts[0].Split('.').Length!=4)) throw new ArgumentException("Invalid capture mask.");
            for(int i=0;i<bytes.Length;i++) {int keep=Math.Max(0,Math.Min(8,bits-i*8));bytes[i]=(byte)(bytes[i] & (keep==0 ? 0 : 255 << (8-keep)));}
            return new Prefix {Bytes=bytes,Bits=bits};
        }
        internal static string CanonicalPrefix(string value) {return ParsePrefix(value).ToString();}
        private static bool Overlaps(Prefix left,Prefix right)
        {
            if(left.Bytes.Length!=right.Bytes.Length) return false;
            int bits=Math.Min(left.Bits,right.Bits);
            for(int i=0;i<left.Bytes.Length && bits>0;i++) {int keep=Math.Min(bits,8);int mask=255 << (8-keep);if((left.Bytes[i]&mask)!=(right.Bytes[i]&mask)) return false;bits-=keep;}
            return true;
        }
        internal static string Domain(string value,bool local)
        {
            string input=(value ?? "").Trim();if(input.EndsWith(".",StringComparison.Ordinal)) input=input.Substring(0,input.Length-1);
            string ascii;
            try {ascii=new IdnMapping().GetAscii(input).ToLowerInvariant();}catch(ArgumentException){throw new ArgumentException("Invalid capture domain.");}
            string[] labels=ascii.Split('.');
            if(ascii.Length>253 || (!local && labels.Length<2) || labels.Any(label=>label.Length<1 || label.Length>63 || !Regex.IsMatch(label,"^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$"))) throw new ArgumentException("Invalid or overly broad DNS namespace.");
            IPAddress address;if(IPAddress.TryParse(ascii,out address)) throw new ArgumentException("IP literal is not a domain selector.");
            return ascii;
        }
        private static bool Within(string domain,string parent) { return domain==parent || domain.EndsWith("."+parent,StringComparison.Ordinal); }
        private static ReadOnlyCollection<string> Frozen(IEnumerable<string> values) {return Array.AsReadOnly(values.Distinct(StringComparer.Ordinal).OrderBy(value=>value,StringComparer.Ordinal).ToArray());}
        public static SelectiveRoutePlan Compile(IEnumerable<string> domains,IEnumerable<string> cidrs,IEnumerable<string> localDomains,IEnumerable<string> processNames,IEnumerable<string> unexpandedRuleSets=null)
        {
            if(domains==null || cidrs==null || localDomains==null || processNames==null) throw new ArgumentException("Complete capture inputs required.");
            var local=new HashSet<string>(localDomains.Select(value=>Domain(value,true)),StringComparer.Ordinal);
            var names=new HashSet<string>(StringComparer.Ordinal);
            foreach(string raw in domains) {
                string domain=Domain(raw,false);
                if(local.Any(parent=>Within(domain,parent))) throw new ArgumentException("Local namespace cannot be selected for proxying.");
                names.Add(domain);if(names.Count>250000) throw new ArgumentException("DNS policy requires a separately verified larger-scale implementation.");
            }
            // Keep parent suffixes without quadratic comparisons over the full domain set.
            var compact=new List<string>();
            foreach(string name in names) {
                string suffix=name;bool covered=false;int dot;
                while((dot=suffix.IndexOf('.'))>=0) {suffix=suffix.Substring(dot+1);if(names.Contains(suffix)){covered=true;break;}}
                if(!covered) compact.Add(name);
            }
            var protectedRanges=ProtectedPrefixes.Select(ParsePrefix).ToArray();
            var routes=new HashSet<string>(StringComparer.Ordinal);int explicitCount=0;
            foreach(string raw in cidrs) {
                Prefix prefix=ParsePrefix(raw);
                if(prefix.Bits<(prefix.Bytes.Length==4 ? 8 : 16) || protectedRanges.Any(range=>Overlaps(prefix,range))) throw new ArgumentException("Capture overlaps a default, local, special-use or FakeIP route.");
                if(routes.Add(prefix.ToString())) explicitCount++;
                if(explicitCount>10000) throw new ArgumentException("Route scale requires explicit acceptance testing.");
            }
            routes.Add("198.18.0.0/15");routes.Add("2001:2::/48");
            var unsupported=Frozen(processNames.Where(value=>!String.IsNullOrWhiteSpace(value)));
            var unexpanded=Frozen(unexpandedRuleSets ?? new string[0]);
            return new SelectiveRoutePlan {
                DomainSuffixes=Frozen(compact),CaptureNamespaces=Frozen(compact.Select(value=>"."+value)),
                BypassNamespaces=Frozen(local.Select(value=>"."+value)),RouteAddresses=Frozen(routes),UnsupportedProcessNames=unsupported,
                UnexpandedRuleSets=unexpanded,
                CanActivate=(unexpanded.Count==0 && unsupported.Count==0 && (compact.Count>0 || explicitCount>0))
            };
        }
    }
}
