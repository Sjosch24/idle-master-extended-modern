using System;
using System.Net;
using System.Text;
using System.Xml;
using IdleMasterExtended.Properties;

namespace IdleMasterExtended
{
    internal class SteamProfile
    {
        internal static string GetSteamId()
        {
            var steamid = WebUtility.UrlDecode(Settings.Default.steamLoginSecure);
            var index = steamid.IndexOfAny(new[] { '|' }, 0);
            return index != -1 ? steamid.Remove(index) : steamid;
        }

        internal static string GetSteamUrl()
        {
            return "https://steamcommunity.com/profiles/" + GetSteamId();
        }

        internal static string GetSignedAs()
        {
            var steamUrl = GetSteamUrl();
            var userName = "User " + GetSteamId();
            try
            {
                string xmlRaw;
                using (var client = new WebClient())
                {
                    client.Encoding = Encoding.UTF8;
                    xmlRaw = client.DownloadString(string.Format("{0}/?xml=1", steamUrl));
                }
                var xml = new XmlDocument();
                xml.LoadXml(xmlRaw);
                var nameNode = xml.SelectSingleNode("//steamID");
                if (nameNode != null)
                    userName = WebUtility.HtmlDecode(nameNode.InnerText);
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "SteamProfile -> GetSignedAs, for steamUrl = " + steamUrl);
            }
            return localization.strings.signed_in_as + " " + userName;
        }
    }
}
