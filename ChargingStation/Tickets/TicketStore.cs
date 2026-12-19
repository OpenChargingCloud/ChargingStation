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

using System.Diagnostics.CodeAnalysis;
using System.Globalization;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Illias;

using cloud.charging.open.protocols.WWCP.ChargingTickets;
using org.GraphDefined.Vanaheimr.COSE;

#endregion

namespace cloud.charging.open.ChargingStation.Tickets
{

    /// <summary>
    /// A ticket issuer of an EMSP as this station was given it -
    /// SetTicketIssuers' algorithm, kid and PEM, kept as they came - and as
    /// it believes it.
    /// </summary>
    /// <param name="Algorithm">The name of its algorithm, as it was given: "ML-DSA-44-Ed25519" or "ES256".</param>
    /// <param name="KeyId">Its kid as hex, as it was given.</param>
    /// <param name="PEM">Its certificate as PEM, as it was given.</param>
    /// <param name="Certificate">What it is believed as: read from the three.</param>
    public sealed record HeldTicketIssuer(String                   Algorithm,
                                          String                   KeyId,
                                          String                   PEM,
                                          TicketIssuerCertificate  Certificate)
    {

        #region (static) TryParse(Algorithm, KeyId, PEM, out Issuer, out Error)

        /// <summary>
        /// A ticket issuer as SetTicketIssuers names it, believed no further
        /// than its kid, its algorithm and its certificate agree - see
        /// <see cref="TicketIssuerCertificate.TryParse"/>.
        /// </summary>
        public static Boolean TryParse(String                                       Algorithm,
                                       String                                       KeyId,
                                       String                                       PEM,
                                       [NotNullWhen(true)]  out HeldTicketIssuer?   Issuer,
                                       [NotNullWhen(false)] out String?             Error)
        {

            Issuer = null;

            if (!TicketIssuerCertificate.TryParse(Algorithm, KeyId, PEM, out var certificate, out Error))
                return false;

            Issuer = new HeldTicketIssuer(Algorithm.Trim(), KeyId.Trim(), PEM.Trim(), certificate);
            return true;

        }

        #endregion

        #region ToJSON()

        /// <summary>
        /// As the file keeps it: as it was given.
        /// </summary>
        public JObject ToJSON()

            => new (
                   new JProperty("algorithm",  Algorithm),
                   new JProperty("kid",        KeyId),
                   new JProperty("pem",        PEM)
               );

        #endregion

    }


    /// <summary>
    /// What this station holds to start a charge on a charging ticket by
    /// itself (white paper "Charging Tickets", section 10.4), kept in one file
    /// beside its configuration: the ticket issuers and the status list of
    /// every EMSP its CSMS gave them of, the latest "iat" of any status list
    /// it ever took, and the tickets it started on until each is over.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The issuers are kept as they were given and read again at a start; one
    /// that no longer reads is said and dropped. The status list is kept as
    /// the bytes the EMSP signed, and read again at a start without being
    /// checked again: it was checked when it was taken, by an issuer the
    /// station held then, and is believed until its "exp" though its issuer
    /// may have left since.
    /// </para>
    /// <para>
    /// The clock floor never goes down - not when an EMSP's issuers or list
    /// are taken away, not at a restart: a station never takes now as earlier
    /// than it, so that a clock that went back makes no list young again.
    /// </para>
    /// <para>
    /// Every change is written first, beside the file and moved over it, and
    /// only then held: what this station answers its CSMS, or an app, is
    /// what it will still hold after a crash.
    /// </para>
    /// </remarks>
    public sealed class TicketStore
    {

        #region Data

        /// <summary>
        /// The name of its file, beside the station's configuration.
        /// </summary>
        public const String  DefaultFileName  = "tickets.json";

        private readonly Lock           sync   = new ();
        private readonly TimeProvider   clock;
        private volatile State          state  = State.Empty;

        /// <summary>
        /// What is held of one EMSP.
        /// </summary>
        private sealed record EMSPEntry(IReadOnlyList<HeldTicketIssuer>  Issuers,
                                        Byte[]?                          StatusMessage,
                                        TicketStatusList?                StatusList);

        /// <summary>
        /// All that is held, as one: replaced as a whole, never changed.
        /// </summary>
        private sealed record State(IReadOnlyDictionary<String, EMSPEntry>       EMSPs,
                                    DateTimeOffset?                              ClockFloor,
                                    IReadOnlyDictionary<String, DateTimeOffset>  Started)
        {
            public static readonly State Empty = new (new Dictionary<String, EMSPEntry>(), null, new Dictionary<String, DateTimeOffset>());
        }

        #endregion

        #region Properties

        /// <summary>The file it is kept in.</summary>
        public String           Path        { get; }

        /// <summary>
        /// The latest "iat" of any status list this station ever took, or null
        /// where it took none: it never takes now as earlier than that.
        /// </summary>
        public DateTimeOffset?  ClockFloor
            => state.ClockFloor;

        /// <summary>
        /// The EMSPs it holds issuers or a status list of, in order.
        /// </summary>
        public IReadOnlyList<String> EMSPs
            => [.. state.EMSPs.Keys.Order(StringComparer.Ordinal)];

        #endregion

        #region Constructor(s)

        /// <summary>
        /// Open what is kept in the given file.
        /// </summary>
        /// <param name="Path">The file.</param>
        /// <param name="Clock">Where the time is read, to let go of the tickets that are over.</param>
        /// <param name="Unreadable">Said of what could not be read, and was dropped.</param>
        public TicketStore(String           Path,
                           TimeProvider?    Clock       = null,
                           Action<String>?  Unreadable  = null)
        {

            this.Path   = System.IO.Path.GetFullPath(Path);
            this.clock  = Clock ?? TimeProvider.System;

            if (!File.Exists(this.Path))
                return;

            try
            {

                // Times as text: read as dates, they are what the machine's
                // culture makes of them.
                var json     = JsonConvert.DeserializeObject<JObject>(
                                   File.ReadAllText(this.Path),
                                   new JsonSerializerSettings { DateParseHandling = DateParseHandling.None }
                               ) ?? new JObject();

                var emsps    = new Dictionary<String, EMSPEntry>(StringComparer.Ordinal);
                var started  = new Dictionary<String, DateTimeOffset>(StringComparer.Ordinal);

                DateTimeOffset? floor = TryMoment(json["clockFloor"], out var moment) ? moment : null;

                foreach (var entry in (json["emsps"] as JArray ?? []).OfType<JObject>())
                {

                    var emsp = entry.Value<String>("emsp")?.Trim();

                    if (String.IsNullOrEmpty(emsp) || emsps.ContainsKey(emsp))
                    {
                        Unreadable?.Invoke($"'{this.Path}' holds an entry that is of no EMSP, or of one twice: {entry.ToString(Formatting.None)}");
                        continue;
                    }

                    var issuers = new List<HeldTicketIssuer>();

                    foreach (var issuer in (entry["issuers"] as JArray ?? []).OfType<JObject>())
                    {
                        if (HeldTicketIssuer.TryParse(issuer.Value<String>("algorithm") ?? "",
                                                      issuer.Value<String>("kid")       ?? "",
                                                      issuer.Value<String>("pem")       ?? "",
                                                      out var held,
                                                      out var notHeld))
                            issuers.Add(held);
                        else
                            Unreadable?.Invoke($"'{this.Path}' holds a ticket issuer of {emsp} that is no longer believed, and is dropped: {notHeld}");
                    }

                    Byte[]?            message  = null;
                    TicketStatusList?  list     = null;

                    if (entry.Value<String>("status") is String status)
                    {
                        if (TryReadStatusList(status, emsp, out var bytes, out var read, out var notRead))
                        {
                            message  = bytes;
                            list     = read;
                        }
                        else
                            Unreadable?.Invoke($"'{this.Path}' holds a status list of {emsp} that cannot be read, and is dropped: {notRead}");
                    }

                    // Taken when it was taken: the floor is never below it,
                    // whatever the file says of the floor.
                    if (list is not null && (floor is null || list.IssuedAt > floor))
                        floor = list.IssuedAt;

                    if (issuers.Count > 0 || list is not null)
                        emsps[emsp] = new EMSPEntry(issuers, message, list);

                }

                // A ticket that is over is let go of - by the station's clock,
                // and never before the floor.
                var now = this.clock.GetUtcNow();

                if (floor is DateTimeOffset notBefore && notBefore > now)
                    now = notBefore;

                foreach (var entry in (json["started"] as JArray ?? []).OfType<JObject>())
                {
                    if (entry.Value<String>("id") is String id &&
                        id.Length == TicketStatusList.IdLength * 2 &&
                        id.All(Char.IsAsciiHexDigit) &&
                        TryMoment(entry["exp"], out var notAfter))
                    {
                        if (notAfter > now)
                            started[id.ToLowerInvariant()] = notAfter;
                    }
                    else
                        Unreadable?.Invoke($"'{this.Path}' holds a ticket started on that cannot be read: {entry.ToString(Formatting.None)}");
                }

                state = new State(emsps, floor, started);

            }
            catch (Exception e)
            {
                Unreadable?.Invoke($"'{this.Path}' could not be read: {e.Message}");
            }

        }

        #endregion


        #region IssuersOf(EMSP) / StatusListOf(EMSP) / StatusMessageOf(EMSP)

        /// <summary>
        /// The ticket issuers held of the given EMSP, as they were given; none
        /// where it holds none.
        /// </summary>
        public IReadOnlyList<HeldTicketIssuer> IssuersOf(String EMSP)

            => state.EMSPs.TryGetValue(EMSP, out var entry)
                   ? entry.Issuers
                   : [];

        /// <summary>
        /// The status list held of the given EMSP - the one of the latest
        /// "iat" it was given -, or null.
        /// </summary>
        public TicketStatusList? StatusListOf(String EMSP)

            => state.EMSPs.TryGetValue(EMSP, out var entry)
                   ? entry.StatusList
                   : null;

        /// <summary>
        /// That status list as the EMSP signed it, or null.
        /// </summary>
        public Byte[]? StatusMessageOf(String EMSP)

            => state.EMSPs.TryGetValue(EMSP, out var entry)
                   ? entry.StatusMessage
                   : null;

        #endregion

        #region WasStartedOn(TicketId) / StartedOn(Now)

        /// <summary>
        /// Whether this station started on the ticket of the given id before,
        /// and has not let go of it since: it lets go once the ticket is over.
        /// </summary>
        public Boolean WasStartedOn(Byte[] TicketId)

            => state.Started.ContainsKey(IdOf(TicketId));

        /// <summary>
        /// How many of the tickets this station started on are not over at the
        /// given time.
        /// </summary>
        public Int32 StartedOn(DateTimeOffset Now)

            => state.Started.Values.Count(notAfter => notAfter > Now);

        #endregion


        #region TryReplaceIssuers(EMSP, Issuers, out Error)

        /// <summary>
        /// Hold the given ticket issuers of an EMSP in place of the ones held
        /// before - none takes them all away, and the station then believes no
        /// ticket of that EMSP. Its status list stays: once held, it is
        /// believed until its "exp".
        /// </summary>
        /// <param name="EMSP">The EMSP, as its party: "DE*GDF".</param>
        /// <param name="Issuers">Its issuers, every one of them read.</param>
        /// <param name="Error">Why they could not be written down: nothing was changed.</param>
        public Boolean TryReplaceIssuers(String                            EMSP,
                                         IReadOnlyList<HeldTicketIssuer>   Issuers,
                                         [NotNullWhen(false)] out String?  Error)
        {
            lock (sync)
            {

                var now    = state;
                var emsps  = new Dictionary<String, EMSPEntry>(now.EMSPs, StringComparer.Ordinal);
                var entry  = emsps.TryGetValue(EMSP, out var held) ? held : null;

                if (Issuers.Count == 0 && entry?.StatusList is null)
                    emsps.Remove(EMSP);
                else
                    emsps[EMSP] = new EMSPEntry([.. Issuers], entry?.StatusMessage, entry?.StatusList);

                return TryHold(now with { EMSPs = emsps }, out Error);

            }
        }

        #endregion

        #region TryKeepStatusList(EMSP, Message, List, out Error)

        /// <summary>
        /// Hold the given status list of an EMSP, taken as OfflineTicketCheck
        /// takes one, in place of the one held before, and raise the clock
        /// floor to its "iat".
        /// </summary>
        /// <param name="EMSP">The EMSP, as its party: "DE*GDF".</param>
        /// <param name="Message">The list, the bytes the EMSP signed.</param>
        /// <param name="List">The list, as it was read from them.</param>
        /// <param name="Error">Why it could not be written down: nothing was changed.</param>
        public Boolean TryKeepStatusList(String                            EMSP,
                                         Byte[]                            Message,
                                         TicketStatusList                  List,
                                         [NotNullWhen(false)] out String?  Error)
        {
            lock (sync)
            {

                var now    = state;
                var emsps  = new Dictionary<String, EMSPEntry>(now.EMSPs, StringComparer.Ordinal) {
                                 [EMSP] = new EMSPEntry(now.EMSPs.TryGetValue(EMSP, out var held) ? held.Issuers : [],
                                                        [.. Message],
                                                        List)
                             };

                var floor  = now.ClockFloor is DateTimeOffset before && before >= List.IssuedAt
                                 ? before
                                 : List.IssuedAt;

                return TryHold(now with { EMSPs = emsps, ClockFloor = floor }, out Error);

            }
        }

        #endregion

        #region TryMarkStarted(TicketId, NotAfter, out Error)

        /// <summary>
        /// Write down that this station starts on the ticket of the given id -
        /// written before this answers true: one ticket, one charge, after a
        /// crash as before. False where it started on it before, or where it
        /// could not be written down.
        /// </summary>
        /// <param name="TicketId">The ticket's id, 16 bytes.</param>
        /// <param name="NotAfter">Its "exp": until then it is kept.</param>
        /// <param name="Error">Why not.</param>
        public Boolean TryMarkStarted(Byte[]                            TicketId,
                                      DateTimeOffset                    NotAfter,
                                      [NotNullWhen(false)] out String?  Error)
        {
            lock (sync)
            {

                var now  = state;
                var id   = IdOf(TicketId);

                if (now.Started.ContainsKey(id))
                {
                    Error = $"This station started on the ticket {id} before: one ticket, one charge.";
                    return false;
                }

                var started = new Dictionary<String, DateTimeOffset>(now.Started, StringComparer.Ordinal) {
                                  [id] = NotAfter
                              };

                return TryHold(now with { Started = started }, out Error);

            }
        }

        #endregion


        #region (private) TryHold(Next, out Error)

        /// <summary>
        /// Write the given state - beside the file first and moved over it, so
        /// that a crash leaves the old file or the new one - and hold it once
        /// it is written. The tickets that are over are let go of on the way,
        /// by the station's clock and never before its floor. Called with the
        /// lock held.
        /// </summary>
        private Boolean TryHold(State                             Next,
                                [NotNullWhen(false)] out String?  Error)
        {

            var now   = clock.GetUtcNow();

            if (Next.ClockFloor is DateTimeOffset floor && floor > now)
                now = floor;

            var next  = Next with {
                            Started = Next.Started.Where(entry => entry.Value > now).
                                                   ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal)
                        };

            try
            {

                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path) ?? ".");

                var temporary = Path + ".new";

                File.WriteAllText(temporary, ToJSON(next).ToString(Formatting.Indented));
                File.Move(temporary, Path, overwrite: true);

            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Error = $"'{Path}' could not be written: {e.Message}";
                return false;
            }

            state  = next;
            Error  = null;
            return true;

        }

        #endregion

        #region (private static) ToJSON(State)

        private static JObject ToJSON(State State)
        {

            var json = new JObject();

            if (State.ClockFloor is DateTimeOffset floor)
                json.Add("clockFloor", Moment(floor));

            json.Add("emsps",    new JArray(State.EMSPs.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => {

                                     var emsp = new JObject(
                                                    new JProperty("emsp",     entry.Key),
                                                    new JProperty("issuers",  new JArray(entry.Value.Issuers.Select(issuer => issuer.ToJSON())))
                                                );

                                     if (entry.Value.StatusMessage is Byte[] message)
                                         emsp.Add("status", Convert.ToBase64String(message));

                                     return emsp;

                                 })));

            json.Add("started",  new JArray(State.Started.OrderBy(entry => entry.Value).Select(entry => new JObject(
                                     new JProperty("id",   entry.Key),
                                     new JProperty("exp",  Moment(entry.Value))
                                 ))));

            return json;

        }

        #endregion

        #region (private static) TryReadStatusList(Base64, EMSP, out Message, out List, out Error)

        /// <summary>
        /// A status list as the file keeps it - the bytes the EMSP signed, as
        /// Base64 -, read but not checked again: it was checked when it was
        /// taken.
        /// </summary>
        private static Boolean TryReadStatusList(String                                      Base64,
                                                 String                                      EMSP,
                                                 [NotNullWhen(true)]  out Byte[]?            Message,
                                                 [NotNullWhen(true)]  out TicketStatusList?  List,
                                                 [NotNullWhen(false)] out String?            Error)
        {

            Message  = null;
            List     = null;

            try
            {
                Message = Convert.FromBase64String(Base64);
            }
            catch (FormatException)
            {
                Error = "it is no Base64.";
                return false;
            }

            if (!COSESign.TryParse(Message, out var sign, out var notCOSE) || sign.Payload is null)
            {
                Error = $"it is no COSE_Sign with its payload{(notCOSE is not null ? $": {notCOSE}" : ".")}";
                return false;
            }

            if (!TicketStatusList.TryDecode(sign.Payload, out List, out Error))
                return false;

            if (List.EMSP != EMSP)
            {
                Error  = $"it is {List.EMSP}'s.";
                List   = null;
                return false;
            }

            return true;

        }

        #endregion

        #region (private static) IdOf(TicketId) / Moment(Time) / TryMoment(JSON, out Moment)

        /// <summary>
        /// A ticket's id as it is kept: hexadecimal, lower case, as the idToken
        /// of its transaction.
        /// </summary>
        private static String IdOf(Byte[] TicketId)
            => OfflineTicketCheck.IdTokenOf(TicketId);

        private static String Moment(DateTimeOffset Time)
            => Time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

        /// <summary>
        /// A time as this store writes it - read with the invariant culture,
        /// whatever the machine's is.
        /// </summary>
        private static Boolean TryMoment(JToken? JSON, out DateTimeOffset Moment)
        {

            Moment = default;

            return JSON?.Type == JTokenType.String &&
                   DateTimeOffset.TryParse(JSON.Value<String>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out Moment);

        }

        #endregion

    }

}
