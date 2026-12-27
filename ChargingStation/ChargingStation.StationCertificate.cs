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

using System.Collections.Concurrent;

using cloud.charging.open.protocols.WWCP;
using cloud.charging.open.protocols.WWCP.NetworkingNode;

using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod.PKI;

using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Certificates;
using cloud.charging.open.protocols.WWCP.Node.Connections;
using cloud.charging.open.protocols.OCPP.Node.Connections;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// The certificate this station shows its CSMS, asked for and brought over
    /// OCPP 2.1 (use cases A02 and A03): a key made here, its signing request
    /// in SignCertificate, the certificate in CertificateSigned - and the roots
    /// a CSMS installs for its own servers with InstallCertificate.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The key never leaves the station. A new one is made for every request,
    /// with the subject and the kind of key of the identity it replaces, and
    /// waits in the station's certificate store - among its signing requests -
    /// until its certificate comes: together they are a TLS identity of the
    /// store then, as one brought to the station with its key is. The connection keeps showing the
    /// certificate it has: nothing is switched before there is something to
    /// switch to.
    /// </para>
    /// <para>
    /// CertificateSigned is answered first and acted on a moment later, so
    /// that the answer still goes out over the connection it came in on. Then
    /// every connection that showed the old certificate shows the new one from
    /// its next connect on: one that is up stays up, as only an explicit
    /// command closes a connection that is up. Where the new one does not get
    /// through within <see cref="ANewCertificateGetsThroughWithin"/> of being
    /// tried, the connection goes back to the certificate it had: a certificate its CSMS does not let in
    /// must not be the end of a station that had one that worked. The identity
    /// before is kept either way, and is taken out on the Client identities page.
    /// </para>
    /// <para>
    /// The name servers over TLS that are shown the old one ("certificateId" of
    /// "dns.servers") follow by themselves, each once it answers a question asked
    /// with the new one: until then it is shown the old one, so that a Local
    /// Controller that does not know the new one yet goes on resolving names.
    /// </para>
    /// <para>
    /// Asked for when the CSMS says so - TriggerMessage of
    /// SignChargingStationCertificate - and by the station itself, once per
    /// day at most, where the certificate it shows runs out within
    /// <see cref="RenewsDaysBefore"/> days: looked at when it connects, and from
    /// time to time while its connections stand. One that only name servers are
    /// shown is asked for likewise - see ChargingStation.NameServerCertificate.cs.
    /// </para>
    /// <para>
    /// OCPP 2.1 only: the OCPP 1.6 node takes the roots, and asks for no
    /// certificate here. A V2G certificate is refused - this station has no
    /// key of its own a vehicle would be shown.
    /// </para>
    /// </remarks>
    public partial class ChargingStation
    {

        #region (record) PendingStationCertificate

        /// <summary>
        /// A key whose certificate was asked for, and what it is to replace.
        /// </summary>
        /// <param name="KeyId">The new key, which waits in the certificate store for its certificate.</param>
        /// <param name="Replaces">The identity the connections show now, or null where they show none.</param>
        /// <param name="Connections">The connections that are switched to it.</param>
        /// <param name="RequestId">The id of the SignCertificate request.</param>
        /// <param name="AskedAt">When it was asked for.</param>
        /// <param name="ByHand">Whether somebody made the key and sent its request, rather than the station by itself: such a key is kept whatever its CSMS says.</param>
        private sealed record PendingStationCertificate(String                 KeyId,
                                                        String?                Replaces,
                                                        IReadOnlyList<String>  Connections,
                                                        Int32                  RequestId,
                                                        DateTimeOffset         AskedAt,
                                                        Boolean                ByHand = false);

        #endregion

        #region Data

        /// <summary>
        /// How many days before the certificate it shows runs out a station asks
        /// for the next one by itself.
        /// </summary>
        public const Int32 RenewsDaysBefore = 30;

        /// <summary>
        /// How often at most a station asks by itself for the certificate that
        /// replaces the one of a key: a CSMS that says no, or brings one it
        /// does not let in, is not asked at every connection.
        /// </summary>
        public static readonly TimeSpan RenewsAtMostEvery = TimeSpan.FromDays(1);

        private readonly ConcurrentDictionary<String, PendingStationCertificate>  pendingStationCertificates  = new (StringComparer.Ordinal);

        // When the station last asked by itself for the certificate that is
        // to replace the one of a key: once a day, however often it connects.
        private readonly ConcurrentDictionary<String, DateTimeOffset>             renewalAskedAt              = new (StringComparer.Ordinal);

        private          CSMSRootCertificates?                                    csmsRootCertificates;

        private          Int32                                                    signCertificateRequestIds;

        #endregion

        #region Properties

        /// <summary>
        /// How long after CertificateSigned was answered the connections are
        /// switched to the new certificate: long enough for the answer to be on
        /// its way.
        /// </summary>
        internal TimeSpan SwitchesToANewCertificateAfter       { get; set; } = TimeSpan.FromSeconds(2);

        /// <summary>
        /// How long a connection that is tried with a new certificate has to
        /// get through before it goes back to the one it had.
        /// </summary>
        internal TimeSpan ANewCertificateGetsThroughWithin     { get; set; } = TimeSpan.FromSeconds(60);

        /// <summary>
        /// The roots for its back ends a CSMS installs, lists and deletes: TLS
        /// roots of this station's certificate store, for "ocpp".
        /// </summary>
        internal CSMSRootCertificates CSMSRootCertificates
            => csmsRootCertificates ??= new CSMSRootCertificates(this);

        /// <summary>
        /// The keys whose certificate was asked for and has not come yet.
        /// </summary>
        public IReadOnlyCollection<String> KeysWaitingForTheirCertificate
            => [.. pendingStationCertificates.Keys];

        #endregion


        #region (internal) AttachStationCertificate(Node)

        /// <summary>
        /// What the OCPP 2.1 node answers of the station's certificate:
        /// CertificateSigned, the trigger of SignChargingStationCertificate,
        /// and the roots of its CSMS.
        /// </summary>
        internal void AttachStationCertificate(OCPPv2_1.CS.TestChargingStationNode Node)
        {

            Node.OnCertificateSignedByOwner  = CertificateSigned;
            Node.OnSignCertificateTrigger    = SignCertificateTrigger;

            Node.CertificateSources.Add(CSMSRootCertificates);

        }

        #endregion


        #region (private) ConnectionsShowingACertificate(ConnectionId = null)

        /// <summary>
        /// The wss:// connections as OCPP 2.1 a certificate would be shown on:
        /// the given one, or all of them - those that show one already first.
        /// </summary>
        private ConnectionEntry[] ConnectionsShowingACertificate(String? ConnectionId = null)

            => [.. Connections.Connections.
                               Where          (connection => connection.OCPPVersion == OCPPVersion.OCPP2_1 &&
                                                             connection.IsSecure                           &&
                                                             !connection.IsSSH                             &&
                                                             (ConnectionId is null || connection.Id == ConnectionId)).
                               OrderByDescending(connection => connection.CertificateId is not null).
                               ThenByDescending (connection => ConnectionStates.TryGetValue(connection.Id, out var state) &&
                                                               state.Status == ConnectionStatus.Connected)];

        #endregion

        #region (private static) IdentityOf(Connection)

        /// <summary>
        /// Who the station says it is on a connection: the last segment of the
        /// address it connects to, which is the name its CSMS knows it by.
        /// </summary>
        private static String? IdentityOf(ConnectionEntry Connection)
        {

            var text   = Connection.URL.ToString();
            var query  = text.IndexOfAny([ '?', '#' ]);

            if (query >= 0)
                text = text[..query];

            var identity = Uri.UnescapeDataString(text.TrimEnd('/')[(text.TrimEnd('/').LastIndexOf('/') + 1)..]);

            // "wss://csms.example.org" has no segment: its last one is the host.
            return identity.Length > 0 && !text.TrimEnd('/').EndsWith("//" + identity, StringComparison.Ordinal)
                       ? identity
                       : null;

        }

        #endregion


        #region AskForAStationCertificate(Why, ConnectionId = null)

        /// <summary>
        /// Make a new key and ask the CSMS for its certificate in
        /// SignCertificate. The connections go on showing what they show until
        /// CertificateSigned brings it.
        /// </summary>
        /// <param name="Why">Why it is asked for, for the log.</param>
        /// <param name="ConnectionId">The connection it is for; every wss:// connection as OCPP 2.1 that shows the same certificate where none is given.</param>
        /// <returns>Whether the CSMS accepted the request, and what there is to say about it.</returns>
        public async Task<(Boolean Accepted, String Said)> AskForAStationCertificate(String   Why,
                                                                                     String?  ConnectionId   = null)
        {

            var candidates = ConnectionsShowingACertificate(ConnectionId);

            if (candidates.Length == 0)
                return (false, ConnectionId is null
                                   ? "This station makes no wss:// connection as OCPP 2.1 a certificate could be shown on."
                                   : $"'{ConnectionId}' is no wss:// connection as OCPP 2.1 of this station.");

            var first       = candidates[0];
            var replaces    = first.CertificateId;
            var before      = Certificates.Get(replaces, CertificateKind.TLSIdentity);

            // Every connection that shows the same certificate gets the new
            // one: it is the station's, not the connection's.
            var connections = candidates.Where (connection => connection.CertificateId == replaces &&
                                                              (replaces is not null || connection.Id == first.Id)).
                                         Select(connection => connection.Id).
                                         ToArray();

            var subject     = before?.Subject ?? IdentityOf(first) ?? cs02.Id.ToString();

            // With the kind of key of the one it replaces, where that is a
            // kind this station makes, for what that one is for.
            SigningRequest? request;
            String?         error;

            if (!Certificates.TryCreateRequest(CertificateKind.TLSIdentity, subject, KeyAlgorithmOf(before), null, UsagesOf(before), null, out request, out error, out _) &&
                !(before is not null && Certificates.TryCreateRequest(CertificateKind.TLSIdentity, subject, null, null, UsagesOf(before), null, out request, out error, out _)))
            {
                Log.Warning($"No certificate could be asked for, as {Why}: no key could be made for '{subject}': {error}", "ocpp", "certificates", "security");
                return (false, $"No key could be made for '{subject}': {error}");
            }

            var keyId  = request!.Id;
            var csr    = request. CSR;

            // One at a time for what it replaces: a key that waited for a
            // certificate that never came is of no use to anybody.
            // The key somebody made by hand is theirs to remove.
            foreach (var waiting in pendingStationCertificates.Values.Where(waiting => waiting.Replaces == replaces).ToArray())
                if (pendingStationCertificates.TryRemove(waiting.KeyId, out _) && !waiting.ByHand)
                    Certificates.TryRemoveRequest(waiting.KeyId, out _, out _);

            var pending = new PendingStationCertificate(keyId,
                                                        replaces,
                                                        connections,
                                                        Interlocked.Increment(ref signCertificateRequestIds),
                                                        TimeProvider.GetUtcNow());

            pendingStationCertificates[pending.KeyId] = pending;

            try
            {

                var response = await cs02.OCPP.OUT.SignCertificate(
                                         new OCPPv2_1.CS.SignCertificateRequest(
                                             SourceRouting.To(NetworkingNode_Id.CSMS),
                                             pending.RequestId,
                                             csr,
                                             OCPPv2_1.CertificateSigningUse.ChargingStationCertificate
                                         )
                                     );

                if (response.Status != OCPPv2_1.GenericStatus.Accepted)
                {

                    var said = $"The CSMS answered {OCPPv2_1.GenericStatusExtensions.AsText(response.Status)}" +
                               (response.StatusInfo is not null ? $" ({response.StatusInfo.ReasonCode}{(response.StatusInfo.AdditionalInfo is not null ? ": " + response.StatusInfo.AdditionalInfo : "")})" : "") +
                               " to SignCertificate.";

                    GiveUpOn(pending);

                    Log.Warning($"A certificate for '{subject}' was asked for, as {Why}, and not promised: {said} The key made for it is gone again.",
                                "ocpp", "certificates", "security");

                    return (false, said);

                }

                Log.Notice($"A certificate for '{subject}' was asked for in SignCertificate, as {Why}: the CSMS accepted the request for the new key {pending.KeyId}" +
                           (replaces is not null ? $", which replaces {replaces}" : "") +
                           $". {(connections.Length == 1 ? "The connection goes" : $"{connections.Length} connections go")} on as before until CertificateSigned brings it.",
                           "ocpp", "certificates", "security");

                return (true, $"The CSMS accepted the request for the new key {pending.KeyId}.");

            }
            catch (Exception e)
            {

                GiveUpOn(pending);

                Log.Warning($"A certificate for '{subject}' could not be asked for, as {Why}: {e.Message}", "ocpp", "certificates", "security");

                return (false, e.Message);

            }

        }

        #endregion

        #region (private) GiveUpOn(Pending)

        /// <summary>
        /// A key nobody will bring a certificate for is not kept.
        /// </summary>
        private void GiveUpOn(PendingStationCertificate Pending)
        {
            if (pendingStationCertificates.TryRemove(Pending.KeyId, out _) && !Pending.ByHand)
                Certificates.TryRemoveRequest(Pending.KeyId, out _, out _);
        }

        /// <summary>
        /// The kind of key of an identity, as a key is asked for: the kind
        /// this station makes that the certificate says its key is of, or
        /// null - the usual one - where it is none of them.
        /// </summary>
        private static String? KeyAlgorithmOf(CertificateEntry? Identity)
            => Identity is null
                   ? null
                   : KeyAlgorithm.All.FirstOrDefault(algorithm => algorithm.Name.StartsWith(Identity.KeyAlgorithm, StringComparison.OrdinalIgnoreCase))?.Id;

        /// <summary>
        /// What an identity is for, as a key is asked for: null for every use.
        /// </summary>
        private static IEnumerable<String>? UsagesOf(CertificateEntry? Identity)
            => Identity?.Usages?.Select(usage => usage.ToString());

        #endregion

        #region SendSigningRequestToCSMS(KeyId, Why)

        /// <summary>
        /// When the signing request of each key was sent to the CSMS, for the
        /// keys whose certificate has not come yet.
        /// </summary>
        public IReadOnlyDictionary<String, DateTimeOffset> SigningRequestsSentToCSMS
            => pendingStationCertificates.Values.ToDictionary(pending => pending.KeyId,
                                                              pending => pending.AskedAt,
                                                              StringComparer.Ordinal);

        /// <summary>
        /// Send the signing request of a key that is here already, and waits
        /// for its certificate, to the CSMS in SignCertificate.
        /// </summary>
        /// <remarks>
        /// <para>
        /// What <see cref="AskForAStationCertificate"/> does with a key it
        /// makes itself, for a key somebody made: with the subject, the kind
        /// of key and the template they chose. The request goes out as it was
        /// made - a role or a key usage in it is the CSMS's to grant.
        /// </para>
        /// <para>
        /// Where CertificateSigned brings its certificate, the wss://
        /// connections as OCPP 2.1 that show the station's certificate are
        /// switched to it, as for a key the station asked with by itself -
        /// and go back where it does not get through. A key made by hand is
        /// kept whatever the CSMS answers: it may still be taken to a
        /// certificate authority on foot.
        /// </para>
        /// </remarks>
        /// <param name="KeyId">The key whose request is sent.</param>
        /// <param name="Why">Why it is sent, for the log.</param>
        /// <returns>Whether the CSMS accepted the request, and what there is to say about it.</returns>
        public async Task<(Boolean Accepted, String Said)> SendSigningRequestToCSMS(String  KeyId,
                                                                                    String  Why)
        {

            var entry = Certificates.Request(KeyId);

            if (entry is null)
                return (false, Certificates.Get(KeyId) is not null
                                   ? $"'{KeyId}' has its certificate already. Make a new key for a new one."
                                   : $"'{KeyId}' is no key of this station that waits for its certificate.");

            if (entry.Kind != CertificateKind.TLSIdentity)
                return (false, $"The key {KeyId} is for {entry.Kind.WithArticle()}, which is not what this station shows its CSMS.");

            var csr = entry.CSR;

            // Asked of nobody, the node answers for the CSMS that is not
            // there - and "the CSMS rejected it" is not what happened.
            if (!Connections.Connections.Any(connection => connection.OCPPVersion == OCPPVersion.OCPP2_1                     &&
                                                           ConnectionStates.TryGetValue(connection.Id, out var state)        &&
                                                           state.Status == ConnectionStatus.Connected))
            {
                return (false, "This station is not connected to a CSMS as OCPP 2.1 right now, so there is nobody to send the request to. " +
                               "Copy it for whoever issues certificates, or send it once a connection stands.");
            }

            // A key for the name servers alone - see ChargingStation.NameServerCertificate.cs.
            if (IsForNameServers(entry.Label))
                return await SendNameServerRequest(entry, ReplacedAtNameServers(entry.Label), Why, ByHand: true);

            // What it is to replace, where there is a connection it could be
            // shown on: without one it is brought, kept, and chosen by hand.
            var candidates   = ConnectionsShowingACertificate();
            var replaces     = candidates.Length > 0 ? candidates[0].CertificateId : null;

            var connections  = candidates.Where (connection => connection.CertificateId == replaces &&
                                                               (replaces is not null || connection.Id == candidates[0].Id)).
                                          Select(connection => connection.Id).
                                          ToArray();

            var pending      = new PendingStationCertificate(KeyId,
                                                             replaces,
                                                             connections,
                                                             Interlocked.Increment(ref signCertificateRequestIds),
                                                             TimeProvider.GetUtcNow(),
                                                             ByHand: true);

            pendingStationCertificates[KeyId] = pending;

            try
            {

                var response = await cs02.OCPP.OUT.SignCertificate(
                                         new OCPPv2_1.CS.SignCertificateRequest(
                                             SourceRouting.To(NetworkingNode_Id.CSMS),
                                             pending.RequestId,
                                             csr,
                                             OCPPv2_1.CertificateSigningUse.ChargingStationCertificate
                                         )
                                     );

                if (response.Status != OCPPv2_1.GenericStatus.Accepted)
                {

                    var said = $"The CSMS answered {OCPPv2_1.GenericStatusExtensions.AsText(response.Status)}" +
                               (response.StatusInfo is not null ? $" ({response.StatusInfo.ReasonCode}{(response.StatusInfo.AdditionalInfo is not null ? ": " + response.StatusInfo.AdditionalInfo : "")})" : "") +
                               " to SignCertificate.";

                    GiveUpOn(pending);

                    Log.Warning($"The signing request of the key {KeyId} for '{entry.Subject}' was sent to the CSMS, as {Why}, and not accepted: {said} The key is kept.",
                                "ocpp", "certificates", "security");

                    return (false, said);

                }

                Log.Notice($"The signing request of the key {KeyId} for '{entry.Subject}' was sent to the CSMS in SignCertificate, as {Why}, and accepted" +
                           (connections.Length == 0
                                ? ". There is no wss:// connection as OCPP 2.1 to show its certificate on: it is kept once CertificateSigned brings it."
                                : (replaces is not null ? $": it replaces {replaces}" : "") +
                                  $". {(connections.Length == 1 ? "The connection goes" : $"{connections.Length} connections go")} on as before until CertificateSigned brings it."),
                           "ocpp", "certificates", "security");

                return (true, "The CSMS accepted the request. Its certificate comes in CertificateSigned.");

            }
            catch (Exception e)
            {

                GiveUpOn(pending);

                Log.Warning($"The signing request of the key {KeyId} for '{entry.Subject}' could not be sent to the CSMS, as {Why}: {e.Message}", "ocpp", "certificates", "security");

                return (false, e.Message);

            }

        }

        #endregion

        #region (private) RenewStationCertificateIfDue()

        /// <summary>
        /// Ask for the next certificate where the one a wss:// connection as
        /// OCPP 2.1 shows runs out within <see cref="RenewsDaysBefore"/> days,
        /// and none is waited for yet.
        /// </summary>
        private async Task RenewStationCertificateIfDue()
        {

            try
            {

                var now = TimeProvider.GetUtcNow();

                NameServersFollowTheirIdentity(now);

                foreach (var keyId in ConnectionsShowingACertificate().
                                          Select  (connection => connection.CertificateId).
                                          Distinct().
                                          ToArray ())
                {

                    // Waited for as long as an enrolled one, and then asked for
                    // again: a CertificateSigned that got lost is not waited for
                    // until the certificate it was to replace ran out.
                    if (keyId is null                                                                              ||
                        pendingStationCertificates.Values.Any(pending => pending.Replaces == keyId &&
                                                                         now - pending.AskedAt < protocols.OCPP.CertificateEnrollment.PendingFor) ||
                        Certificates.Get(keyId, CertificateKind.TLSIdentity) is not { } showing                     ||
                        showing.NotAfter - now > TimeSpan.FromDays(RenewsDaysBefore)                                 ||
                        (renewalAskedAt.TryGetValue(keyId, out var askedAt) && now - askedAt < RenewsAtMostEvery))
                    {
                        continue;
                    }

                    renewalAskedAt[keyId] = now;

                    var connection = ConnectionsShowingACertificate().First(connection => connection.CertificateId == keyId);

                    var notAfter   = showing.NotAfter;

                    await AskForAStationCertificate(notAfter <= now
                                                        ? $"the certificate it shows ran out on {notAfter:yyyy-MM-dd}"
                                                        : $"the certificate it shows runs out on {notAfter:yyyy-MM-dd}, within {RenewsDaysBefore} days",
                                                    connection.Id);

                }

            }
            catch (Exception e)
            {
                Log.Warning($"Whether the certificate this station shows is to be renewed could not be looked at: {e.Message}", "ocpp", "certificates");
            }

        }

        #endregion


        #region (private) NameServersFollowTheirIdentity(Now)

        /// <summary>
        /// Have name servers shown a certificate that runs out within
        /// <see cref="RenewsDaysBefore"/> days follow to the one that replaced it, for them
        /// or on a connection: for what was not done yet when the station stopped.
        /// </summary>
        /// <remarks>
        /// The one that replaced it is one made to replace it at the name servers, or one a
        /// connection shows, for the same name, of the same issuer, that is good for longer.
        /// Anything else is another identity, and for somebody to choose.
        /// </remarks>
        /// <param name="Now">What time it is.</param>
        private void NameServersFollowTheirIdentity(DateTimeOffset Now)
        {

            foreach (var id in IdentitiesNameServersAreShown().ToArray())
            {

                if (Certificates.Get(id, CertificateKind.TLSIdentity) is not { } shown ||
                    shown.NotAfter - Now > TimeSpan.FromDays(RenewsDaysBefore))
                    continue;

                var follows = FollowsAtNameServers(shown, Now) ??
                              ConnectionsShowingACertificate().
                                  Select(connection => Certificates.Get(connection.CertificateId, CertificateKind.TLSIdentity)).
                                  OfType<CertificateEntry>().
                                  Where (identity => identity.Subject  == shown.Subject &&
                                                     identity.Issuer   == shown.Issuer  &&
                                                     identity.NotAfter >  shown.NotAfter).
                                  MaxBy (identity => identity.NotAfter);

                if (follows is not null)
                    ShowNameServersInstead(id, follows.Id, ChangeOrigin.Renewal);

            }

        }

        #endregion


        #region (private) SignCertificateTrigger(Request)

        /// <summary>
        /// TriggerMessage of SignChargingStationCertificate: a new key is made,
        /// and shown to the CSMS in SignCertificate. A V2G certificate is the
        /// node's to answer, which has none.
        /// </summary>
        private Task<OCPPv2_1.CS.TriggerMessageResponse?> SignCertificateTrigger(OCPPv2_1.CSMS.TriggerMessageRequest Request)
        {

            // The station key, which signs the challenge to an app (white
            // paper "Charging Tickets", section 10.5) - see ChargingStation.StationKey.cs.
            if (Request.RequestedMessage == OCPPv2_1.MessageTrigger.SignChargingTicketCertificate)
            {

                _ = Task.Run(() => AskForAStationKeyCertificate("its CSMS asked for it"));

                return Task.FromResult<OCPPv2_1.CS.TriggerMessageResponse?>(
                           new OCPPv2_1.CS.TriggerMessageResponse(Request, OCPPv2_1.TriggerMessageStatus.Accepted)
                       );

            }

            if (Request.RequestedMessage != OCPPv2_1.MessageTrigger.SignChargingStationCertificate)
                return Task.FromResult<OCPPv2_1.CS.TriggerMessageResponse?>(
                           new OCPPv2_1.CS.TriggerMessageResponse(Request, OCPPv2_1.TriggerMessageStatus.Rejected,
                                                                  new OCPPv2_1.StatusInfo("NotSupported", "This station has no key of its own a vehicle is shown: it asks for a ChargingStationCertificate and a ChargingTicketCertificate only."))
                       );

            if (ConnectionsShowingACertificate().Length == 0)
                return Task.FromResult<OCPPv2_1.CS.TriggerMessageResponse?>(
                           new OCPPv2_1.CS.TriggerMessageResponse(Request, OCPPv2_1.TriggerMessageStatus.Rejected,
                                                                  new OCPPv2_1.StatusInfo("NoTLS", "This station makes no wss:// connection as OCPP 2.1 a certificate could be shown on."))
                       );

            _ = Task.Run(() => AskForAStationCertificate("its CSMS asked for it"));

            return Task.FromResult<OCPPv2_1.CS.TriggerMessageResponse?>(
                       new OCPPv2_1.CS.TriggerMessageResponse(Request, OCPPv2_1.TriggerMessageStatus.Accepted)
                   );

        }

        #endregion

        #region (private) CertificateSigned(Request, CancellationToken)

        /// <summary>
        /// The CSMS brings a certificate: taken where it is one for a key of
        /// this station, and - where that key waited for it - the connections
        /// are switched to it a moment after the answer went out, and show it
        /// from their next connect on.
        /// </summary>
        private Task<OCPPv2_1.CS.CertificateSignedResponse?> CertificateSigned(OCPPv2_1.CSMS.CertificateSignedRequest  Request,
                                                                               CancellationToken                       CancellationToken)
        {

            OCPPv2_1.CS.CertificateSignedResponse Rejected(String ReasonCode, String Why)
            {

                Log.Warning($"A CertificateSigned was rejected ({ReasonCode}): {Why}", "ocpp", "certificates", "security");

                StationCertificateSecurityEvent("InvalidChargingStationCertificate", Why);

                return new OCPPv2_1.CS.CertificateSignedResponse(Request,
                                                                 OCPPv2_1.CertificateSignedStatus.Rejected,
                                                                 new OCPPv2_1.StatusInfo(ReasonCode, Why.Length > 1024 ? Why[..1024] : Why));

            }

            // The certificate of the station key - see ChargingStation.StationKey.cs -,
            // whatever requestId it carries: asked before an enrolled key's.
            if (Request.CertificateType == OCPPv2_1.CertificateSigningUse.ChargingTicketCertificate)
                return Task.FromResult<OCPPv2_1.CS.CertificateSignedResponse?>(
                           StationKeyCertificateBrought(Request.CertificateChain, "OCPP 2.1", out var reasonCode, out var why)
                               ? new OCPPv2_1.CS.CertificateSignedResponse(Request, OCPPv2_1.CertificateSignedStatus.Accepted)
                               : new OCPPv2_1.CS.CertificateSignedResponse(Request, OCPPv2_1.CertificateSignedStatus.Rejected,
                                                                           new OCPPv2_1.StatusInfo(reasonCode!, why!.Length > 1024 ? why[..1024] : why))
                       );

            // The certificate of a key a CSMS had this station make by
            // EnrollCertificate, other than its own - see ChargingStation.Enrollment.cs.
            if (Request.SignCertificateRequestId is Int32 enrolled                       &&
                OCPPConnecting.Enrollments.TryGet(enrolled, out var enrollment)          &&
                enrollment.CertificateType != protocols.OCPP.CertificateEnrollment.ChargingStationCertificate)
            {
                return Task.FromResult<OCPPv2_1.CS.CertificateSignedResponse?>(EnrolledCertificateSigned(Request, enrollment));
            }

            // The certificate of a key for the name servers alone, which this station
            // asked with by itself - see ChargingStation.NameServerCertificate.cs.
            if (Request.CertificateType == OCPPv2_1.CertificateSigningUse.DNSClientCertificate ||
                IsOfAKeyForNameServers(Request.CertificateChain.Select(certificate => certificate.Parsed)))
                return Task.FromResult<OCPPv2_1.CS.CertificateSignedResponse?>(NameServerCertificateSigned(Request));

            if (Request.CertificateType is OCPPv2_1.CertificateSigningUse type &&
                type != OCPPv2_1.CertificateSigningUse.ChargingStationCertificate)
            {
                return Task.FromResult<OCPPv2_1.CS.CertificateSignedResponse?>(
                           Rejected("NotSupported", $"This station keeps no key for a certificate of type {type}: it asked for none.")
                       );
            }

            var pems = new List<String>();

            foreach (var certificate in Request.CertificateChain)
            {

                if (certificate.Parsed is not { } parsed)
                    return Task.FromResult<OCPPv2_1.CS.CertificateSignedResponse?>(
                               Rejected("InvalidCertificate", "The certificate chain holds something that is no PEM encoded X.509 certificate.")
                           );

                pems.Add(parsed.ExportCertificatePem());

            }

            // Into the certificate store, where the key waits for it: put
            // together they are an identity of this station.
            if (!Certificates.TryAnswerRequest(String.Join("\n", pems), out var identity, out var keyId, out var warnings, out var error, out var notSaved))
                return Task.FromResult<OCPPv2_1.CS.CertificateSignedResponse?>(
                           Rejected(notSaved ? "InternalError" : "InvalidCertificate", error)
                       );

            var pending = keyId is not null && pendingStationCertificates.TryRemove(keyId, out var waited)
                              ? waited
                              : null;

            // A key of its own a CSMS had it make by EnrollCertificate waits no longer.
            foreach (var done in OCPPConnecting.Enrollments.All.Where(waiting => waiting.KeyId == keyId))
                OCPPConnecting.Enrollments.Remove(done);

            // Kept beside its key: this runtime cannot show it to anybody.
            if (identity is null)
                Log.Warning($"CertificateSigned brought the certificate of the key {keyId}, which this station cannot show: {String.Join(" ", warnings)}",
                            "ocpp", "certificates", "security");

            else if (pending is not null && pending.Connections.Count > 0)
            {

                Log.Notice($"CertificateSigned brought the certificate of the new key {keyId}: the identity '{identity.Id}'" +
                           (warnings.Count > 0 ? $" ({String.Join(" ", warnings)})" : "") +
                           $". {(pending.Connections.Count == 1 ? "Its connection shows" : $"Its {pending.Connections.Count} connections show")} it from the next connect on; one that is up stays up.",
                           "ocpp", "certificates", "security");

                var shows = identity.Id;

                _ = Task.Run(() => SwitchTo(pending, shows), CancellationToken.None);

            }

            else
                Log.Notice($"CertificateSigned brought the certificate of the key {keyId ?? "of an identity that is here already"}: the identity '{identity.Id}'" +
                           (warnings.Count > 0 ? $" ({String.Join(" ", warnings)})" : "") +
                            ", which no connection waited for. It is chosen on the Connections page.",
                           "ocpp", "certificates", "security");

            return Task.FromResult<OCPPv2_1.CS.CertificateSignedResponse?>(
                       new OCPPv2_1.CS.CertificateSignedResponse(Request, OCPPv2_1.CertificateSignedStatus.Accepted)
                   );

        }

        #endregion

        #region (private) SwitchTo(Pending, Shows)

        /// <summary>
        /// Have the connections show the new certificate from their next connect
        /// on - and go back to the one they had where it does not get through.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A connection that is up stays up with the certificate it showed:
        /// only an explicit command closes a connection that is up ("CSMS
        /// Migration with EVQI Transport Extensions", section 3.5). It shows
        /// the new one when it is made next - when it dropped, or was hung up
        /// - and one that is not up is connected again with it at once.
        /// </para>
        /// <para>
        /// The while <see cref="ANewCertificateGetsThroughWithin"/> counts from
        /// when a connection is tried with the new certificate: one that is up
        /// as it was made before, or waits in reserve, is not. Each one that
        /// does not get through within it goes back on its own; the others go
        /// on waiting for their next connect.
        /// </para>
        /// </remarks>
        /// <param name="Pending">The key that waited, and what it replaces.</param>
        /// <param name="Shows">The identity it became, which the connections show from now on.</param>
        private async Task SwitchTo(PendingStationCertificate  Pending,
                                    String                     Shows)
        {

            try
            {

                await Task.Delay(SwitchesToANewCertificateAfter);

                // The name servers for themselves: each once it lets the new one in,
                // whatever comes of the connections.
                if (Pending.Replaces is not null)
                    ShowNameServersInstead(Pending.Replaces, Shows, ChangeOrigin.Renewal);

                var switchedAt  = TimeProvider.GetUtcNow();
                var switched    = new List<String>();

                foreach (var id in Pending.Connections)
                {

                    // Not one somebody changed meanwhile: that hand knew better.
                    if (Connections.CopyOf(id) is not ConnectionEntry now || now.CertificateId != Pending.Replaces)
                        continue;

                    if (Connections.TrySetCertificate(id, Shows, out var error))
                        switched.Add(id);

                    else
                        Log.Warning($"'{now.Description.FirstText()}' could not be switched to the new certificate '{Shows}': {error}", "ocpp", "certificates", "security");

                }

                if (switched.Count == 0)
                    return;

                StationCertificateSecurityEvent("ReconfigurationOfSecurityParameters",
                                                $"ChargingStationCertificate '{Shows}' is shown" +
                                                (Pending.Replaces is not null ? $" instead of {Pending.Replaces}" : "") +
                                                 " from the next connect on");

                // Made since the switch: the new certificate was shown, and let in.
                Boolean GotThrough(String Id)
                    => ConnectionStates.TryGetValue(Id, out var state)   &&
                       state.Status == ConnectionStatus.Connected       &&
                       state.Since  >= switchedAt;

                // Tried with the new certificate, and not through yet.
                Boolean Tried(String Id)
                    => ConnectionStates.TryGetValue(Id, out var state) &&
                       state.Status is ConnectionStatus.Lost    or
                                       ConnectionStatus.Trying  or
                                       ConnectionStatus.Refused or
                                       ConnectionStatus.Failed;

                var waiting     = new List<String>(switched);
                var triedSince  = new Dictionary<String, DateTimeOffset>(StringComparer.Ordinal);
                var through     = 0;

                while (started && waiting.Count > 0)
                {

                    var now    = DateTimeOffset.UtcNow;
                    var stuck  = new List<String>();

                    foreach (var id in waiting.ToArray())
                    {

                        if (GotThrough(id))
                        {
                            waiting.Remove(id);
                            through++;
                        }

                        // Somebody chose another one meanwhile, or took the
                        // connection away: that hand knew better.
                        else if (Connections.CopyOf(id) is not ConnectionEntry entry || entry.CertificateId != Shows)
                            waiting.Remove(id);

                        else if (!Tried(id))
                            triedSince.Remove(id);

                        else if (!triedSince.TryGetValue(id, out var since))
                            triedSince[id] = now;

                        else if (now - since >= ANewCertificateGetsThroughWithin)
                        {
                            waiting.Remove(id);
                            stuck.Add(id);
                        }

                    }

                    if (stuck.Count > 0)
                        GoBack(Pending, Shows, stuck);

                    if (waiting.Count == 0)
                        break;

                    // Up as it was made before, the next connect may be days away.
                    await Task.Delay(waiting.Any(triedSince.ContainsKey) ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromSeconds(1));

                }

                if (through == switched.Count)
                    Log.Notice($"The new certificate '{Shows}' got through" +
                               (Pending.Replaces is not null ? $". The identity {Pending.Replaces} it replaces is kept, and is taken out on the Client identities page." : "."),
                               "ocpp", "certificates", "security");

            }
            catch (Exception e)
            {
                Log.Warning($"Switching to the new certificate '{Shows}' failed: {e.Message}", "ocpp", "certificates", "security");
            }

        }

        #endregion

        #region (private) GoBack(Pending, Shows, Stuck)

        /// <summary>
        /// The connections that did not get through with the new certificate
        /// show the one they had again - where there is one.
        /// </summary>
        /// <param name="Pending">The key that waited, and what it replaces.</param>
        /// <param name="Shows">The new certificate.</param>
        /// <param name="Stuck">The connections it did not get through on.</param>
        private void GoBack(PendingStationCertificate  Pending,
                            String                     Shows,
                            IReadOnlyList<String>      Stuck)
        {

            // Without one to go back to, the new one is all there is.
            if (Pending.Replaces is null)
            {
                Log.Warning($"The new certificate '{Shows}' did not get through within {ANewCertificateGetsThroughWithin.TotalSeconds:0.#} second(s). " +
                             "There is none to go back to, so it stays.", "ocpp", "certificates", "security");
                return;
            }

            foreach (var id in Stuck)
                if (!Connections.TrySetCertificate(id, Pending.Replaces, out var error))
                    Log.Warning($"Connection '{id}' could not be switched back to the identity {Pending.Replaces}: {error}", "ocpp", "certificates", "security");

            Log.Warning($"The new certificate '{Shows}' did not get through within {ANewCertificateGetsThroughWithin.TotalSeconds:0.#} second(s): " +
                        $"{(Stuck.Count == 1 ? "the connection is" : $"{Stuck.Count} connections are")} connected with the identity {Pending.Replaces} again. " +
                         "The new one is kept, and is chosen on the Connections page once its CSMS lets it in.",
                        "ocpp", "certificates", "security");

            StationCertificateSecurityEvent("InvalidChargingStationCertificate",
                                            $"ChargingStationCertificate '{Shows}' did not get through; back to {Pending.Replaces}");

        }

        #endregion

        #region (private) StationCertificateSecurityEvent(Type, TechInfo)

        /// <summary>
        /// Report a security event about the station's certificate through the
        /// OCPP 2.1 node, which is the one it is brought over.
        /// </summary>
        private void StationCertificateSecurityEvent(String  Type,
                                                     String  TechInfo)
        {

            try
            {
                _ = cs02.QueueSecurityEventAsync(OCPPv2_1.SecurityEventType.Parse(Type), TechInfo.Length > 255 ? TechInfo[..255] : TechInfo);
            }
            catch (Exception e)
            {
                Log.Warning($"The security event '{Type}' could not be queued: {e.Message}", "ocpp", "certificates", "security");
            }

        }

        #endregion

    }

}
