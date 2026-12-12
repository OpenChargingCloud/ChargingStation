/*
 * Copyright (c) 2014-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of ChargingStation <https://github.com/OpenChargingCloud/ChargingStation>
 *
 * Licensed under the Affero GPL license, Version 3.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.gnu.org/licenses/agpl.html
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

#region Usings

using System.Globalization;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

#endregion

namespace cloud.charging.open.ChargingStation.Transactions
{

    /// <summary>
    /// A back end told copies of a transaction said something else of its
    /// token than its owner (Node-Connections-Concept.md 3.6.10, point 9).
    /// </summary>
    /// <param name="At">When the second of the two answers came.</param>
    /// <param name="Transaction">The transaction.</param>
    /// <param name="EVSE">Its EVSE.</param>
    /// <param name="TokenType">The type of its token, where it had one.</param>
    /// <param name="Token">Its token, where it had one.</param>
    /// <param name="Owner">Its owner.</param>
    /// <param name="OwnerStatus">What its owner said of the token.</param>
    /// <param name="Peer">The back end told copies.</param>
    /// <param name="PeerStatus">What that back end said of the token.</param>
    public sealed record TokenStatusDifference(DateTimeOffset  At,
                                               String          Transaction,
                                               Byte            EVSE,
                                               String?         TokenType,
                                               String?         Token,
                                               String          Owner,
                                               String          OwnerStatus,
                                               String          Peer,
                                               String          PeerStatus)
    {

        #region ToJSON() / TryParse(JSON)

        /// <summary>
        /// The difference as one line of its file, and as the API says it.
        /// </summary>
        public JObject ToJSON()
        {

            var json = new JObject(
                           new JProperty("at",           StationTransaction.Moment(At)),
                           new JProperty("transaction",  Transaction),
                           new JProperty("evse",         EVSE)
                       );

            if (TokenType is not null) json["tokenType"] = TokenType;
            if (Token     is not null) json["token"]     = Token;

            json["owner"]        = Owner;
            json["ownerStatus"]  = OwnerStatus;
            json["peer"]         = Peer;
            json["peerStatus"]   = PeerStatus;

            return json;

        }

        /// <summary>
        /// A difference as its file holds it; null where the line is none.
        /// </summary>
        public static TokenStatusDifference? TryParse(JObject JSON)
        {

            if (!StationTransaction.TryMoment(JSON["at"], out var at)                      ||
                JSON["transaction"]?.Value<String>() is not String transaction                ||
                JSON["evse"]?.Type != JTokenType.Integer                                       ||
                JSON["owner"]?.      Value<String>() is not String owner                       ||
                JSON["ownerStatus"]?.Value<String>() is not String ownerStatus                 ||
                JSON["peer"]?.       Value<String>() is not String peer                        ||
                JSON["peerStatus"]?. Value<String>() is not String peerStatus)
                return null;

            var evse = JSON["evse"]!.Value<Int32>();

            if (evse is not (>= 1 and <= 255))
                return null;

            return new TokenStatusDifference(at,
                                             transaction,
                                             (Byte) evse,
                                             JSON["tokenType"]?.Value<String>(),
                                             JSON["token"]?.    Value<String>(),
                                             owner,
                                             ownerStatus,
                                             peer,
                                             peerStatus);

        }

        #endregion

    }


    /// <summary>
    /// Where the back ends told copies of the transactions of this station said
    /// something else of a token than the owner: one file a day of one JSON
    /// object a line, beside the configuration, kept for thirty days
    /// (Node-Connections-Concept.md 3.6.10, point 9).
    /// </summary>
    public sealed class TokenStatusDifferences
    {

        #region Data

        /// <summary>
        /// The directory beside the configuration the files are in.
        /// </summary>
        public const           String    DefaultDirectoryName  = "tokenStatusDifferences";

        /// <summary>
        /// How long a day's file is kept.
        /// </summary>
        public static readonly TimeSpan  KeptFor               = TimeSpan.FromDays(30);

        private readonly Lock sync = new ();

        #endregion

        #region Properties

        /// <summary>
        /// The directory the files are in.
        /// </summary>
        public String  Directory  { get; }

        #endregion

        #region Constructor(s)

        /// <summary>
        /// The differences kept in the given directory.
        /// </summary>
        public TokenStatusDifferences(String Directory)
        {
            this.Directory = Path.GetFullPath(Directory);
        }

        #endregion


        #region Add(Difference)

        /// <summary>
        /// Keep a difference, in the file of its day, and let go of the files
        /// of the days older than thirty days.
        /// </summary>
        public void Add(TokenStatusDifference Difference)
        {
            lock (sync)
            {

                System.IO.Directory.CreateDirectory(Directory);

                File.AppendAllText(FileOf(Difference.At),
                                   Difference.ToJSON().ToString(Formatting.None) + "\n");

                Prune(Difference.At);

            }
        }

        #endregion

        #region Since(Time)

        /// <summary>
        /// The differences kept since the given time, the newest first.
        /// </summary>
        public IReadOnlyList<TokenStatusDifference> Since(DateTimeOffset Time)
        {

            var differences = new List<TokenStatusDifference>();

            lock (sync)
            {

                if (!System.IO.Directory.Exists(Directory))
                    return differences;

                foreach (var file in System.IO.Directory.GetFiles(Directory, "*.jsonl"))
                {

                    if (DayOf(file) is DateOnly day && day.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc) < Time.UtcDateTime)
                        continue;

                    foreach (var line in File.ReadLines(file))
                    {

                        if (String.IsNullOrWhiteSpace(line))
                            continue;

                        try
                        {
                            if (JsonConvert.DeserializeObject<JObject>(line, new JsonSerializerSettings { DateParseHandling = DateParseHandling.None }) is JObject json &&
                                TokenStatusDifference.TryParse(json) is TokenStatusDifference difference &&
                                difference.At >= Time)
                                differences.Add(difference);
                        }
                        catch (JsonException)
                        { }

                    }

                }

            }

            return [.. differences.OrderByDescending(difference => difference.At)];

        }

        #endregion

        #region Prune(Now)

        /// <summary>
        /// Let go of the files of the days older than thirty days.
        /// </summary>
        public void Prune(DateTimeOffset Now)
        {
            lock (sync)
            {

                if (!System.IO.Directory.Exists(Directory))
                    return;

                var oldest = DateOnly.FromDateTime((Now - KeptFor).UtcDateTime);

                foreach (var file in System.IO.Directory.GetFiles(Directory, "*.jsonl"))
                    if (DayOf(file) is DateOnly day && day < oldest)
                        File.Delete(file);

            }
        }

        #endregion


        #region (private) FileOf(Time) / DayOf(File)

        private String FileOf(DateTimeOffset Time)
            => Path.Combine(Directory, Time.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jsonl");

        private static DateOnly? DayOf(String File)

            => DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(File), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                   ? day
                   : null;

        #endregion

    }

}
