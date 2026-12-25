using System;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using HtmlAgilityPack;
using IdleMasterExtended.Properties;

namespace IdleMasterExtended
{
    public class Badge
    {
        public int AppId { get; set; }

        public string Name { get; set; }

        public string StringId
        {
            get { return AppId.ToString(); }
            set { AppId = string.IsNullOrWhiteSpace(value) ? 0 : int.Parse(value); }
        }

        public int RemainingCard { get; set; }

        public double HoursPlayed { get; set; }


        public async Task<bool> CanCardDrops()
        {
            try
            {
                var document = new HtmlDocument();
                var response = await CookieClient.GetHttpAsync(Settings.Default.myProfileURL + "/gamecards/" + StringId);
                // Response should be empty. User should be unauthorised.
                if (string.IsNullOrEmpty(response))
                {
                    return false;
                }
                document.LoadHtml(response);

                var hoursNode = document.DocumentNode.SelectSingleNode("//div[@class=\"badge_title_stats_playtime\"]");
                if (hoursNode == null) return false;
                var hours = Regex.Match(hoursNode.InnerText, @"[0-9\.,]+").Value;

                var cardNode = hoursNode.ParentNode.SelectSingleNode(".//span[@class=\"progress_info_bold\"]");
                var cards = cardNode == null ? string.Empty : Regex.Match(cardNode.InnerText, @"[0-9]+").Value;

                UpdateStats(cards, hours);
                return RemainingCard != 0;
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "Badge -> CanCardDrops, for id = " + AppId);
            }
            return false;
        }

        public void UpdateStats(string remaining, string hours)
        {
            RemainingCard = string.IsNullOrWhiteSpace(remaining) ? 0 : int.Parse(remaining);
            HoursPlayed = ParseHours(hours);
        }

        /// <summary>
        /// Steam serves playtime in en-US form ("1,234.5"). Parsing it with
        /// the current culture misreads "12.5" as 125 on comma-decimal
        /// locales (or throws and aborts the whole badge load), so always
        /// parse invariantly.
        /// </summary>
        private static double ParseHours(string hours)
        {
            double value;
            return !string.IsNullOrWhiteSpace(hours)
                   && double.TryParse(hours, NumberStyles.Number, CultureInfo.InvariantCulture, out value)
                ? value
                : 0d;
        }

        public override string ToString()
        {
            return string.IsNullOrWhiteSpace(Name) ? StringId : Name;
        }

        public Badge(string id, string name, string remaining, string hours)
          : this()
        {
            StringId = id;
            Name = name;
            UpdateStats(remaining, hours);
        }

        // CONSTRUCTOR
        public Badge()
        { }
    }
}
