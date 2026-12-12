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

using org.GraphDefined.Vanaheimr.Illias;

#endregion

namespace cloud.charging.open.ChargingStation.Transactions
{

    /// <summary>
    /// What this station counts for one back end in one transaction: the
    /// sequence number its next TransactionEvent carries (OCPP 2.1), the id the
    /// back end gave the transaction in its answer to StartTransaction (OCPP
    /// 1.6), whether its start was queued for it at all, whether it took the
    /// end, and - for a back end told copies - whether the rest of the
    /// transaction was dropped for it and its token status compared with the
    /// owner's (Node-Connections-Concept.md 3.6.10, round T2).
    /// </summary>
    /// <param name="NextSeqNo">The seqNo of the next TransactionEvent queued for it: counted when queued (Node-Connections-Concept.md 3.6.10, point 5).</param>
    /// <param name="StartQueued">Whether the start of the transaction was queued for it.</param>
    /// <param name="TransactionId16">What it calls the transaction, once it answered StartTransaction.</param>
    /// <param name="TokenStatus">What it said of the token, once it answered the start.</param>
    /// <param name="EndTold">Whether it took the end of the transaction.</param>
    /// <param name="Dropped">Why nothing more of the transaction is told to it - it refused its start, or is no longer a peer -, or null.</param>
    /// <param name="Compared">Whether its token status was compared with the owner's.</param>
    public sealed record TransactionPeer(UInt32   NextSeqNo        = 0,
                                         Boolean  StartQueued      = false,
                                         UInt64?  TransactionId16  = null,
                                         String?  TokenStatus      = null,
                                         Boolean  EndTold          = false,
                                         String?  Dropped          = null,
                                         Boolean  Compared         = false)
    {

        /// <summary>
        /// Whether nothing more of the transaction waits for it: told nothing,
        /// its end taken, or dropped for it.
        /// </summary>
        public Boolean IsDone
            => !StartQueued || EndTold || Dropped is not null;

    }


    /// <summary>
    /// The charging ticket a transaction was started on, and the evidence of
    /// it (white paper "Charging Tickets", sections 10.8 and 10.11): the
    /// ticket and the start request as the phone sent them, the challenge the
    /// station gave for it, the EMSP that promised to pay, and the limits the
    /// station held the charge to.
    /// </summary>
    /// <remarks>
    /// The ticket and the start request are the bytes as they came, and are
    /// kept as Base64: they are what proves that the EMSP promised to pay and
    /// that the holder asked for this start at this EVSE, and a signature
    /// holds only over the bytes it was made over.
    /// </remarks>
    /// <param name="EMSP">The EMSP of the ticket, as its party: "DE*GDF".</param>
    /// <param name="Ticket">The ticket, the COSE_Sign as it came, Base64.</param>
    /// <param name="StartRequest">The start request, the COSE_Sign as it came, Base64.</param>
    /// <param name="Challenge">The challenge the station gave for it, Base64.</param>
    /// <param name="KW">The most power the charge was held to, in kW, or null.</param>
    /// <param name="Minutes">The longest time it was held to, in minutes, or null.</param>
    /// <param name="KWh">The most energy it was held to, in kWh, or null.</param>
    public sealed record TransactionTicket(String    EMSP,
                                           String    Ticket,
                                           String    StartRequest,
                                           String    Challenge,
                                           Decimal?  KW        = null,
                                           UInt32?   Minutes   = null,
                                           Decimal?  KWh       = null)
    {

        #region ToJSON() / TryParse(JSON)

        public JObject ToJSON()
        {

            var json = new JObject(
                           new JProperty("emsp",          EMSP),
                           new JProperty("ticket",        Ticket),
                           new JProperty("startRequest",  StartRequest),
                           new JProperty("challenge",     Challenge)
                       );

            if (KW      is Decimal kW)      json["kW"]      = kW;
            if (Minutes is UInt32  minutes) json["minutes"] = minutes;
            if (KWh     is Decimal kWh)     json["kWh"]     = kWh;

            return json;

        }

        /// <summary>
        /// One read back from disk or from a queued message, or null where it
        /// says nothing usable.
        /// </summary>
        public static TransactionTicket? TryParse(JToken? JSON)
        {

            if (JSON is not JObject json                                          ||
                json["emsp"]?.        Value<String>() is not String emsp          ||
                json["ticket"]?.      Value<String>() is not String ticket        ||
                json["startRequest"]?.Value<String>() is not String startRequest  ||
                json["challenge"]?.   Value<String>() is not String challenge)
                return null;

            return new TransactionTicket(
                       emsp,
                       ticket,
                       startRequest,
                       challenge,
                       json["kW"]?.     Type is JTokenType.Float or JTokenType.Integer ? json["kW"]!. AsDecimal()       : null,
                       json["minutes"]?.Type == JTokenType.Integer                     ? json["minutes"]!.Value<UInt32>() : null,
                       json["kWh"]?.    Type is JTokenType.Float or JTokenType.Integer ? json["kWh"]!.AsDecimal()       : null
                   );

        }

        #endregion

    }


    /// <summary>
    /// A charging session as this station tells its back end of it over OCPP:
    /// where and by whom it was started, what the meter said, whose it is, and
    /// what was counted for each back end told of it.
    /// </summary>
    /// <remarks>
    /// The owner is the peer that was the primary when the transaction began
    /// (EVQITransport 11.4.2): it is told everything of the transaction, and
    /// stays its owner when another peer becomes the primary. It is kept on
    /// disk with the rest, so that a restart in the middle of a transaction
    /// keeps it (Node-Connections-Concept.md 3.6.10, point 3).
    /// </remarks>
    /// <param name="Id">The transaction's id: the transactionId of OCPP 2.1, and this station's own name of it in OCPP 1.6.</param>
    /// <param name="EVSE">The EVSE.</param>
    /// <param name="Connector">The connector of that EVSE.</param>
    /// <param name="Method">How it was started: RFID, LocalApp, AdHoc, PnC, Remote.</param>
    /// <param name="TokenType">The type of its token, as OCPP 2.1 says it - ISO14443, eMAID, Central -, or null where it has none.</param>
    /// <param name="Token">Its token, or null.</param>
    /// <param name="StartedAt">When it began.</param>
    /// <param name="MeterStart_Wh">What the meter of its EVSE said then, in Wh; null where none was read.</param>
    /// <param name="Owner">The peer whose transaction it is, or null where this station had no back end then.</param>
    /// <param name="Peers">What was counted for each back end told of it, by peer.</param>
    /// <param name="StoppedAt">When it ended.</param>
    /// <param name="StopReason">Why it ended: Local, Removed, ImmediateReset, PowerLoss, Remote, EnergyLimitReached, TimeLimitReached.</param>
    /// <param name="MeterStop_Wh">What the meter said when it ended, in Wh.</param>
    /// <param name="EndQueued">Whether its end was queued.</param>
    /// <param name="SignedSession">The session its meter signs, where it signs one: its document goes with the end.</param>
    /// <param name="RemoteStartId">The id the CSMS gave the start, where a RequestStartTransaction started it: told back with it in OCPP 2.1.</param>
    /// <param name="Ticket">The charging ticket it was started on, with its evidence, where it was: told with its start in OCPP 2.1.</param>
    /// <param name="Offline">Whether this station reached no back end when it began, where that was noted: the "offline" of its start in OCPP 2.1.</param>
    public sealed record StationTransaction(String                                        Id,
                                            Byte                                          EVSE,
                                            Byte                                          Connector,
                                            String                                        Method,
                                            String?                                       TokenType,
                                            String?                                       Token,
                                            DateTimeOffset                                StartedAt,
                                            Decimal?                                      MeterStart_Wh,
                                            String?                                       Owner,
                                            IReadOnlyDictionary<String, TransactionPeer>  Peers,
                                            DateTimeOffset?                               StoppedAt      = null,
                                            String?                                       StopReason     = null,
                                            Decimal?                                      MeterStop_Wh   = null,
                                            Boolean                                       EndQueued      = false,
                                            String?                                       SignedSession  = null,
                                            UInt64?                                       RemoteStartId  = null,
                                            TransactionTicket?                            Ticket         = null,
                                            Boolean?                                      Offline        = null)
    {

        #region Properties

        /// <summary>
        /// Whether it is still running.
        /// </summary>
        public Boolean IsRunning
            => StoppedAt is null;

        #endregion


        #region Copies

        /// <summary>
        /// The back ends told copies of this transaction: every one its start
        /// was queued for but its owner, as long as it was not dropped for
        /// them (Node-Connections-Concept.md 3.6.10, round T2).
        /// </summary>
        public IEnumerable<String> Copies

            => Peers.Where (peer => peer.Key != Owner && peer.Value.StartQueued && peer.Value.Dropped is null).
                     Select(peer => peer.Key).
                     OrderBy(peer => peer, StringComparer.Ordinal);

        #endregion

        #region PeerOf(Peer) / WithPeer(Peer, Counted)

        /// <summary>
        /// What was counted for the given peer: nothing yet where it was told nothing.
        /// </summary>
        public TransactionPeer PeerOf(String Peer)
            => Peers.TryGetValue(Peer, out var counted) ? counted : new TransactionPeer();

        /// <summary>
        /// The transaction with what is counted for the given peer now.
        /// </summary>
        public StationTransaction WithPeer(String           Peer,
                                           TransactionPeer  Counted)
        {
            var peers = new Dictionary<String, TransactionPeer>(Peers) { [Peer] = Counted };
            return this with { Peers = peers };
        }

        #endregion


        #region ToJSON() / TryParse(JSON)

        public JObject ToJSON()
        {

            var json = new JObject(
                           new JProperty("id",         Id),
                           new JProperty("evse",       EVSE),
                           new JProperty("connector",  Connector),
                           new JProperty("method",     Method),
                           new JProperty("startedAt",  Moment(StartedAt))
                       );

            void Add(String Name, Object? Value)
            {
                if (Value is not null)
                    json[Name] = JToken.FromObject(Value);
            }

            Add("tokenType",     TokenType);
            Add("token",         Token);
            Add("meterStart_Wh", MeterStart_Wh);
            Add("owner",         Owner);

            json["peers"] = new JObject(
                                Peers.OrderBy(peer => peer.Key, StringComparer.Ordinal).Select(peer => {
                                    var counted = new JObject(
                                                      new JProperty("nextSeqNo",    peer.Value.NextSeqNo),
                                                      new JProperty("startQueued",  peer.Value.StartQueued)
                                                  );
                                    if (peer.Value.TransactionId16 is UInt64 id)
                                        counted["transactionId16"] = id;
                                    if (peer.Value.TokenStatus is String status)
                                        counted["tokenStatus"] = status;
                                    if (peer.Value.EndTold)
                                        counted["endTold"] = true;
                                    if (peer.Value.Dropped is String dropped)
                                        counted["dropped"] = dropped;
                                    if (peer.Value.Compared)
                                        counted["compared"] = true;
                                    return new JProperty(peer.Key, counted);
                                })
                            );

            Add("stoppedAt",     StoppedAt is DateTimeOffset stoppedAt ? Moment(stoppedAt) : null);
            Add("stopReason",    StopReason);
            Add("meterStop_Wh",  MeterStop_Wh);
            Add("signedSession", SignedSession);
            Add("remoteStartId", RemoteStartId);
            Add("offline",       Offline);

            if (Ticket is not null)
                json["ticket"] = Ticket.ToJSON();

            if (EndQueued)
                json["endQueued"] = true;

            return json;

        }

        /// <summary>
        /// One read back from disk, or null where it says nothing usable.
        /// </summary>
        public static StationTransaction? TryParse(JObject JSON)
        {

            var id         = JSON["id"]?.       Value<String>();
            var evse       = JSON["evse"]?.     Type == JTokenType.Integer ? JSON["evse"]!.     Value<Int32>() : 0;
            var connector  = JSON["connector"]?.Type == JTokenType.Integer ? JSON["connector"]!.Value<Int32>() : 1;
            var method     = JSON["method"]?.   Value<String>();

            if (String.IsNullOrEmpty(id) || evse is not (>= 1 and <= 255) || connector is not (>= 1 and <= 255) ||
                method is null || !TryMoment(JSON["startedAt"], out var startedAt))
                return null;

            var peers = new Dictionary<String, TransactionPeer>();

            if (JSON["peers"] is JObject peersJSON)
                foreach (var peer in peersJSON.Properties())
                    if (peer.Value is JObject counted)
                        peers[peer.Name] = new TransactionPeer(
                                               counted["nextSeqNo"]?.Type == JTokenType.Integer ? counted["nextSeqNo"]!.Value<UInt32>() : 0,
                                               counted["startQueued"]?.Type == JTokenType.Boolean && counted["startQueued"]!.Value<Boolean>(),
                                               counted["transactionId16"]?.Type == JTokenType.Integer ? counted["transactionId16"]!.Value<UInt64>() : null,
                                               counted["tokenStatus"]?.Value<String>(),
                                               counted["endTold"]?.Type == JTokenType.Boolean && counted["endTold"]!.Value<Boolean>(),
                                               counted["dropped"]?.Value<String>(),
                                               counted["compared"]?.Type == JTokenType.Boolean && counted["compared"]!.Value<Boolean>()
                                           );

            return new StationTransaction(
                       id,
                       (Byte) evse,
                       (Byte) connector,
                       method,
                       JSON["tokenType"]?.Value<String>(),
                       JSON["token"]?.    Value<String>(),
                       startedAt,
                       Amount(JSON["meterStart_Wh"]),
                       JSON["owner"]?.    Value<String>(),
                       peers,
                       TryMoment(JSON["stoppedAt"], out var stoppedAt) ? stoppedAt : null,
                       JSON["stopReason"]?.Value<String>(),
                       Amount(JSON["meterStop_Wh"]),
                       JSON["endQueued"]?.Type == JTokenType.Boolean && JSON["endQueued"]!.Value<Boolean>(),
                       JSON["signedSession"]?.Value<String>(),
                       JSON["remoteStartId"]?.Type == JTokenType.Integer ? JSON["remoteStartId"]!.Value<UInt64>() : null,
                       TransactionTicket.TryParse(JSON["ticket"]),
                       JSON["offline"]?.Type == JTokenType.Boolean ? JSON["offline"]!.Value<Boolean>() : null
                   );

        }

        #endregion

        #region (internal static) Moment(Time) / TryMoment(JSON, out Moment)

        internal static String Moment(DateTimeOffset Time)
            => Time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

        /// <summary>
        /// A time as this station writes it - read with the invariant culture,
        /// whatever the machine's is.
        /// </summary>
        internal static Boolean TryMoment(JToken? JSON, out DateTimeOffset Moment)
        {

            Moment = default;

            return JSON?.Type == JTokenType.String &&
                   DateTimeOffset.TryParse(JSON.Value<String>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out Moment);

        }

        private static Decimal? Amount(JToken? JSON)
            => JSON?.Type is JTokenType.Float or JTokenType.Integer ? JSON.AsDecimal() : null;

        #endregion

    }


    /// <summary>
    /// The transactions of this station, kept in one file: the running ones,
    /// and the ended ones as long as the queue of a back end may still hold a
    /// message of them.
    /// </summary>
    public sealed class TransactionStore
    {

        #region Data

        /// <summary>
        /// The name of its file, beside the station's configuration.
        /// </summary>
        public const           String    DefaultFileName  = "transactions.json";

        /// <summary>
        /// How long an ended transaction is kept: as long as a message of it
        /// may wait in a queue - the oldest a queue keeps one.
        /// </summary>
        public static readonly TimeSpan  KeepEndedFor     = protocols.WWCP.NetworkingNode.MessageQueue.DefaultMaxAge;

        private readonly Lock                                     sync          = new ();
        private readonly Dictionary<String, StationTransaction>  transactions  = [];

        #endregion

        #region Properties

        /// <summary>The file they are kept in.</summary>
        public String  Path  { get; }

        #endregion

        #region Constructor(s)

        /// <summary>
        /// Open the transactions kept in the given file.
        /// </summary>
        /// <param name="Path">The file.</param>
        /// <param name="Unreadable">Said of what could not be read.</param>
        public TransactionStore(String           Path,
                                Action<String>?  Unreadable = null)
        {

            this.Path = System.IO.Path.GetFullPath(Path);

            if (!File.Exists(this.Path))
                return;

            try
            {

                // Times as text: read as dates, they are what the machine's
                // culture makes of them.
                var json = JsonConvert.DeserializeObject<JObject>(
                               File.ReadAllText(this.Path),
                               new JsonSerializerSettings { DateParseHandling = DateParseHandling.None }
                           );

                foreach (var entry in (json?["transactions"] as JArray ?? []).OfType<JObject>())
                {
                    if (StationTransaction.TryParse(entry) is StationTransaction transaction)
                        transactions[transaction.Id] = transaction;
                    else
                        Unreadable?.Invoke($"'{this.Path}' holds an entry that is no transaction: {entry.ToString(Formatting.None)}");
                }

            }
            catch (Exception e)
            {
                Unreadable?.Invoke($"'{this.Path}' could not be read: {e.Message}");
            }

        }

        #endregion


        #region All / Of(Id) / Running / RunningAt(EVSE)

        /// <summary>
        /// All of them, the one that began first first.
        /// </summary>
        public IReadOnlyList<StationTransaction> All
        {
            get
            {
                lock (sync)
                    return transactions.Values.OrderBy(transaction => transaction.StartedAt).ToArray();
            }
        }

        /// <summary>
        /// The one of that id, or null.
        /// </summary>
        public StationTransaction? Of(String Id)
        {
            lock (sync)
                return transactions.TryGetValue(Id, out var transaction) ? transaction : null;
        }

        /// <summary>
        /// The ones still running.
        /// </summary>
        public IReadOnlyList<StationTransaction> Running
        {
            get
            {
                lock (sync)
                    return transactions.Values.Where(transaction => transaction.IsRunning).OrderBy(transaction => transaction.StartedAt).ToArray();
            }
        }

        /// <summary>
        /// The one running at the given EVSE, or null.
        /// </summary>
        public StationTransaction? RunningAt(Byte EVSE)
        {
            lock (sync)
                return transactions.Values.Where(transaction => transaction.IsRunning && transaction.EVSE == EVSE).
                                           OrderByDescending(transaction => transaction.StartedAt).
                                           FirstOrDefault();
        }

        #endregion

        #region Keep(Transaction) / Change(Id, Change)

        /// <summary>
        /// Keep a transaction as it stands now, in place of how it stood before,
        /// and let go of the ended ones no queue can hold a message of any more.
        /// </summary>
        /// <param name="Transaction">The transaction.</param>
        /// <param name="Now">What time it is.</param>
        /// <exception cref="IOException">When it could not be written down.</exception>
        public void Keep(StationTransaction  Transaction,
                         DateTimeOffset      Now)
        {
            lock (sync)
            {
                transactions[Transaction.Id] = Transaction;
                Write(Now);
            }
        }

        /// <summary>
        /// Change the transaction of that id as the given function says - read,
        /// changed and written as one, so that two changes at once do not undo
        /// each other -, answering it as it stands now, or null where there is
        /// none of that id.
        /// </summary>
        /// <exception cref="IOException">When it could not be written down.</exception>
        public StationTransaction? Change(String                                          Id,
                                          Func<StationTransaction, StationTransaction>  Change,
                                          DateTimeOffset                                  Now)
        {
            lock (sync)
            {

                if (!transactions.TryGetValue(Id, out var transaction))
                    return null;

                var changed = Change(transaction);

                transactions[Id] = changed;
                Write(Now);

                return changed;

            }
        }

        #endregion

        #region Forget(Id, Now)

        /// <summary>
        /// Let go of the transaction of that id: an ended one nothing is told of
        /// any more - its end was taken by its back end, or it had none. Every
        /// change writes all that are kept; one kept for no use makes every
        /// later change of every other one the slower.
        /// </summary>
        /// <exception cref="IOException">When it could not be written down.</exception>
        public void Forget(String          Id,
                           DateTimeOffset  Now)
        {
            lock (sync)
            {
                if (transactions.Remove(Id))
                    Write(Now);
            }
        }

        #endregion

        #region (private) Write(Now)

        /// <summary>
        /// Write them all, beside the file first and moved over it, so that a
        /// crash leaves the old file or the new one. Called with the lock held.
        /// </summary>
        private void Write(DateTimeOffset Now)
        {

            foreach (var gone in transactions.Values.Where(transaction => transaction.StoppedAt is DateTimeOffset stoppedAt &&
                                                                          Now - stoppedAt > KeepEndedFor).
                                                     Select(transaction => transaction.Id).
                                                     ToArray())
                transactions.Remove(gone);

            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path) ?? ".");

            var temporary = Path + ".new";

            File.WriteAllText(
                temporary,
                new JObject(
                    new JProperty("transactions", new JArray(transactions.Values.OrderBy(transaction => transaction.StartedAt).Select(transaction => transaction.ToJSON())))
                ).ToString(Formatting.Indented)
            );

            File.Move(temporary, Path, overwrite: true);

        }

        #endregion

    }

}
