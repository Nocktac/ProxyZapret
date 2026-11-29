using System;
using System.Net;

namespace ProxyZapret
{
    internal static class SubscriptionTransport
    {
        public static string[] Candidates(string url)
        {
            Uri primary;
            if(!Uri.TryCreate(url,UriKind.Absolute,out primary) ||
                (primary.Scheme!=Uri.UriSchemeHttps && !(primary.Scheme==Uri.UriSchemeHttp && primary.IsLoopback)) ||
                !String.IsNullOrEmpty(primary.UserInfo))
                throw new ArgumentException("A valid HTTPS subscription URL is required.");
            if(primary.Scheme!=Uri.UriSchemeHttps || primary.Port!=443)return new[]{primary.AbsoluteUri};
            var backup=new UriBuilder(primary){Port=7443};
            return new[]{primary.AbsoluteUri,backup.Uri.AbsoluteUri};
        }

        public static string DownloadString(string url,Func<string,string> download)
        {
            var candidates=Candidates(url);
            for(int index=0;index<candidates.Length;index++){
                try{return download(candidates[index]);}
                catch(WebException){if(index==candidates.Length-1)throw;}
            }
            throw new InvalidOperationException("No subscription endpoint available.");
        }
    }
}
