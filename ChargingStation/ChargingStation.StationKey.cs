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
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json.Linq;

using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Security;

using cloud.charging.open.protocols.WWCP;
using cloud.charging.open.protocols.WWCP.NetworkingNode;
using cloud.charging.open.protocols.WWCP.ChargingTickets;
using cloud.charging.open.protocols.WWCP.Node.Certificates;
using cloud.charging.open.protocols.WWCP.Node.Connections;
using cloud.charging.open.protocols.OCPP.Node.Connections;

using cloud.charging.open.ChargingStation.Configuration;

using OCPPv1_6 = cloud.charging.open.protocols.OCPPv1_6;
using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

using BCX509Certificate = Org.BouncyCastle.X509.X509Certificate;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// The station key: what this station signs the challenge it answers an
    /// app's nonce with (white paper "Charging Tickets", section 10.5) - a key
    /// of the station alone, not its TLS key, nor its SSH key, nor a key of its
    /// meters. ES256, made here on first need, kept in the station's
    /// certificate store as a key of its own kind, readable by its owner
    /// alone, and certified by the CPO through its CSMS.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Certified as the station's own certificate is (use case A02): its
    /// signing request in SignCertificate, of the type
    /// "ChargingTicketCertificate" over OCPP 2.1, and the certificate - up to
    /// the CPO's root - in CertificateSigned of that type. Over OCPP 1.6 the
    /// SignCertificate of the security extension says no type: this station
    /// asks for no other certificate over it, and the certificate that comes
    /// in CertificateSigned is taken for the key it was made for.
    /// </para>
    /// <para>
    /// Asked for right after the key was made, once a CSMS accepted the
    /// station, whenever it is asked for - TriggerMessage of
    /// SignChargingTicketCertificate, or ExtendedTriggerMessage of
    /// SignChargePointCertificate over OCPP 1.6 - and by the station itself
    /// within <see cref="RenewsDaysBefore"/> days of the certificate running
    /// out, or where its certificate names an extended key usage - as one
    /// does that was asked for before the key only signed (clientAuth), and
    /// which an app refuses -, for the same key: a new key is made only
    /// when somebody asks for one, on the Tickets page or with
    /// "tickets key new".
    /// </para>
    /// <para>
    /// Without a certificate the station signs all the same, without
    /// "x5chain" and with its key identifier - the SHA-256 of its public key -
    /// in the unprotected header: the app decides what it makes of it, and
    /// tickets start as they do otherwise. The Tickets page warns.
    /// </para>
    /// </remarks>
    public partial class ChargingStation
    {

        #region Data

        /// <summary>
        /// The kind of the station key in the certificate store.
        /// </summary>
        /// <remarks>
        /// Asked for each time rather than kept in a field: the kinds the store
        /// keeps are a static field of another part of this class, whose
        /// initializers run in no order one could rely on. A kind is defined
        /// once per name, and the same one comes back every time.
        /// <para>
        /// It only signs: its signing request names no extended key usage, as
        /// the one for the same key again does, so that an app checks its
        /// certificate against the CPO's roots without naming a purpose the
        /// certificate is restricted to - and a TLS client's certificate of
        /// the same roots, which names clientAuth, is none it takes for it.
        /// </para>
        /// </remarks>
        public static CertificateKind StationKeyKind
            => CertificateKind.Define("stationKey", CertificateGroup.Credential,
                                     "station key - what this station signs its challenge to an app with, before the app hands it a charging ticket, with its private key",
                                     "a station key", "tickets/stationKey", 17, SignsOnly: true);

        /// <summary>
        /// The algorithm of the station key, as the certificate store names it.
        /// </summary>
        public const String StationKeyAlgorithm = "ecdsa-p256";

        private readonly Lock   stationKeyLock  = new();
        private DateTimeOffset? stationKeyAskedAt;
        private String?         stationKeyAskedOver;
        private Int32           stationKeyRequestIds;

        private readonly ConcurrentDictionary<String, String[]> stationKeyPurposes = new();

        #endregion


        #region (record) StationKeyInfo

        /// <summary>
        /// The station key as the Tickets page shows it.
        /// </summary>
        /// <param name="KeyId">What the certificate store calls the key: where its public key hashes to.</param>
        /// <param name="IdentityId">What it calls its certificate, where there is one.</param>
        /// <param name="Fingerprint">The SHA-256 of its public key, as hex: the key identifier of a challenge signed without a certificate.</param>
        /// <param name="PublicKey">Its public key, as PEM.</param>
        /// <param name="Subject">Whom its certificate - or its signing request - names.</param>
        /// <param name="Issuer">Who issued its certificate.</param>
        /// <param name="NotAfter">Until when its certificate is good.</param>
        public sealed record StationKeyInfo(String           KeyId,
                                            String?          IdentityId,
                                            String           Fingerprint,
                                            String           PublicKey,
                                            String           Subject,
                                            String?          Issuer,
                                            DateTimeOffset?  NotAfter)
        {

            /// <summary>
            /// Whether the CPO certified it.
            /// </summary>
            public Boolean IsCertified
                => IdentityId is not null;

        }

        #endregion

        #region (private) CurrentStationKey()

        /// <summary>
        /// The station key: the certified one whose certificate names no
        /// extended key usage and runs longest - one that names one only where
        /// none else is -, or else the newest key that waits for its
        /// certificate - or none.
        /// </summary>
        private (CertificateEntry? Identity, SigningRequest? Request) CurrentStationKey()
        {

            var identity = Certificates.UsableByKind(StationKeyKind).
                                        Where            (entry => entry.HasPrivateKey).
                                        OrderBy          (entry => PurposesOf(entry).Length > 0).
                                        ThenByDescending (entry => entry.NotAfter).
                                        FirstOrDefault   ();

            if (identity is not null)
                return (identity, null);

            return (null, Certificates.Requests.FirstOrDefault(request => request.Kind == StationKeyKind && request.CannotBeHeldUp is null));

        }

        #endregion

        #region (private) PurposesOf(Identity)

        /// <summary>
        /// The extended key usages the certificate of a station key names:
        /// none, as the key only signs - but clientAuth where it was certified
        /// before, which an app refuses (see <see cref="StationKeyKind"/>).
        /// Read once per certificate.
        /// </summary>
        private String[] PurposesOf(CertificateEntry Identity)
        {

            if (stationKeyPurposes.TryGetValue(Identity.Thumbprint, out var known))
                return known;

            if (!Certificates.TryLoad(Identity, out var certificate, out _))
                return [];

            using (certificate)
            {

                String[] purposes = [.. certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().
                                        SelectMany(usages => usages.EnhancedKeyUsages.Cast<Oid>()).
                                        Select    (usage  => usage.Value switch {
                                                                 "1.3.6.1.5.5.7.3.1"  => "serverAuth",
                                                                 "1.3.6.1.5.5.7.3.2"  => "clientAuth",
                                                                 "1.3.6.1.5.5.7.3.3"  => "codeSigning",
                                                                 "1.3.6.1.5.5.7.3.4"  => "emailProtection",
                                                                 "1.3.6.1.5.5.7.3.8"  => "timeStamping",
                                                                 "1.3.6.1.5.5.7.3.9"  => "OCSPSigning",
                                                                 "2.5.29.37.0"        => "anyExtendedKeyUsage",
                                                                 var other            => other ?? "?"
                                                             })];

                return stationKeyPurposes[Identity.Thumbprint] = purposes;

            }

        }

        #endregion

        #region StationKey

        /// <summary>
        /// The station key, or null where none was made yet.
        /// </summary>
        public StationKeyInfo? StationKey
        {
            get
            {

                var (identity, request) = CurrentStationKey();

                if (identity is not null && TryLoadStationKey(identity, null, out var key, out var chain, out _))
                {
                    foreach (var certificate in chain)
                        certificate.Dispose();
                    using var ecdsa = key;
                    var spki = ecdsa.ExportSubjectPublicKeyInfo();
                    return new StationKeyInfo(KeyIdOf(spki),
                                              identity.Id,
                                              Convert.ToHexString(SHA256.HashData(spki)),
                                              PemEncoding.WriteString("PUBLIC KEY", spki),
                                              identity.Subject,
                                              identity.Issuer,
                                              identity.NotAfter);
                }

                if (request is not null && TryLoadStationKey(null, request, out key, out _, out _))
                {
                    using var ecdsa = key;
                    var spki = ecdsa.ExportSubjectPublicKeyInfo();
                    return new StationKeyInfo(request.Id,
                                              null,
                                              Convert.ToHexString(SHA256.HashData(spki)),
                                              PemEncoding.WriteString("PUBLIC KEY", spki),
                                              request.Subject,
                                              null,
                                              null);
                }

                return null;

            }
        }

        /// <summary>
        /// What the certificate store calls a key: the first 16 characters of
        /// the SHA-256 of its public key, as hex.
        /// </summary>
        private static String KeyIdOf(Byte[] SubjectPublicKeyInfo)
            => Convert.ToHexString(SHA256.HashData(SubjectPublicKeyInfo))[..CertificateEntry.IdLength].ToLowerInvariant();

        #endregion

        #region (private) TryLoadStationKey(Identity, Request, out Key, out Chain, out Error)

        /// <summary>
        /// The private key of a certified station key and its certificate up to
        /// the CPO's root, as the store keeps them - or of a key that waits for
        /// its certificate, without one.
        /// </summary>
        private Boolean TryLoadStationKey(CertificateEntry?                       Identity,
                                          SigningRequest?                         Request,
                                          [NotNullWhen(true)]  out ECDsa?         Key,
                                          out IReadOnlyList<X509Certificate2>     Chain,
                                          [NotNullWhen(false)] out String?        Error)
        {

            Key    = null;
            Chain  = [];
            Error  = null;

            try
            {

                if (Identity is not null)
                {

                    if (!Certificates.TryLoad(Identity, out var certificate, out Error))
                        return false;

                    using (certificate)
                    {

                        Key = certificate.GetECDsaPrivateKey();

                        if (Key is null)
                        {
                            Error = $"The station key '{Identity.Id}' is no ECDSA key, or its private key is not there.";
                            return false;
                        }

                    }

                    // The certificate first, then those above it, as the store
                    // keeps them: PKCS#12, read for their public parts alone.
                    var all       = X509CertificateLoader.LoadPkcs12CollectionFromFile(Certificates.FullPath(Identity), null, X509KeyStorageFlags.EphemeralKeySet);
                    var ownIndex  = all.ToList().FindIndex(certificate => certificate.HasPrivateKey);
                    var own       = ownIndex >= 0 ? all[ownIndex] : null;

                    Chain = own is null
                                ? [.. all]
                                : [ own, .. all.Where(certificate => !ReferenceEquals(certificate, own)) ];

                    return true;

                }

                if (Request is not null)
                {

                    Key = ECDsa.Create();
                    Key.ImportFromPem(File.ReadAllText(Path.Combine(Certificates.Directory, CertificateStore.RequestsDirectoryName, $"{Request.Id}.key.pem")));

                    return true;

                }

                Error = "This station has no station key yet.";
                return false;

            }
            catch (Exception e)
            {
                Key?.Dispose();
                Key   = null;
                Error = $"The station key could not be read: {e.Message}";
                return false;
            }

        }

        #endregion

        #region (private) TryMakeStationKey(Why, out Request, out Error)

        /// <summary>
        /// Make a new station key, which waits in the certificate store for its
        /// certificate - named for this station's id in the roaming networks,
        /// or its OCPP identity where it has none.
        /// </summary>
        private Boolean TryMakeStationKey(String                                   Why,
                                          [NotNullWhen(true)]  out SigningRequest? Request,
                                          [NotNullWhen(false)] out String?         Error)
        {

            var subject = Operator.StationId ?? cs02.Id.ToString();

            if (!Certificates.TryCreateRequest(StationKeyKind, subject, StationKeyAlgorithm, null, null, $"Station key of {subject}", out Request, out Error, out _))
            {
                Log.Warning($"No station key could be made, as {Why}: {Error}", "tickets", "certificates", "security");
                return false;
            }

            Log.Notice($"A station key {Request.Id} was made for '{subject}', as {Why}: the challenge to an app is signed with it, and its certificate is asked of the CSMS.",
                       "tickets", "certificates", "security");

            return true;

        }

        #endregion

        #region (private) TryEnsureStationKey(Why, out Error)

        /// <summary>
        /// The station key, made where there is none yet - and its certificate
        /// asked for at once where a CSMS can be asked, unless whoever wants
        /// the key is about to ask for it.
        /// </summary>
        private Boolean TryEnsureStationKey(String                            Why,
                                            Boolean                           AskForItsCertificate,
                                            [NotNullWhen(false)] out String?  Error)
        {

            lock (stationKeyLock)
            {

                var (identity, request) = CurrentStationKey();

                if (identity is not null || request is not null)
                {
                    Error = null;
                    return true;
                }

                if (!TryMakeStationKey(Why, out _, out Error))
                    return false;

            }

            if (AskForItsCertificate && CSMSToAskForTheStationKey() is not null)
                _ = Task.Run(() => AskForAStationKeyCertificate("its key was just made"));

            return true;

        }

        #endregion


        #region TryIssueStationChallenge(Nonce, out Signed, out Error)

        /// <summary>
        /// Answer an app's nonce with a challenge of this station, signed with
        /// its station key (section 10.5): its id in the roaming networks, its
        /// EVSEs, its clock, the nonce, and a challenge good for one attempt at
        /// any of its EVSEs, for a minute at the most.
        /// </summary>
        /// <param name="Nonce">The 16 bytes the app sent.</param>
        /// <param name="Signed">The challenge, signed - with "x5chain" where the station key has its certificate.</param>
        /// <param name="Error">Why there is none.</param>
        public Boolean TryIssueStationChallenge(Byte[]                                      Nonce,
                                                [NotNullWhen(true)]  out StationChallenge?  Signed,
                                                [NotNullWhen(false)] out String?            Error)
        {

            Signed = null;

            if (Nonce is not { Length: StationChallenge.Length })
            {
                Error = $"The app's nonce is {StationChallenge.Length} bytes.";
                return false;
            }

            if (Operator.StationId is not String stationId)
            {
                Error = $"This station has no id in the roaming networks: '{OperatorConfiguration.SectionName}.stationId', such as \"DE*GEF*S2\".";
                return false;
            }

            if (!TryEnsureStationKey("an app asked for a challenge", true, out Error))
                return false;

            var (identity, request) = CurrentStationKey();

            if (!TryLoadStationKey(identity, request, out var key, out var chain, out Error))
                return false;

            using (key)
            {

                try
                {

                    var privateKey  = PrivateKeyFactory.CreateKey(key.ExportPkcs8PrivateKey());
                    var parser      = new Org.BouncyCastle.X509.X509CertificateParser();
                    var bcChain     = chain.Select(certificate => parser.ReadCertificate(certificate.RawData)).ToArray();

                    foreach (var certificate in chain)
                        certificate.Dispose();

                    var challenge   = IssueTicketChallenge(Nonce);

                    Signed          = StationChallenge.Sign(stationId,
                                                            challenge.EVSEs,
                                                            challenge.IssuedAt,
                                                            Nonce,
                                                            challenge.Value,
                                                            privateKey,
                                                            bcChain,
                                                            bcChain.Length == 0
                                                                ? SHA256.HashData(key.ExportSubjectPublicKeyInfo())
                                                                : null);

                    Error           = null;
                    return true;

                }
                catch (Exception e)
                {
                    Error = $"The challenge could not be signed: {e.Message}";
                    Log.Warning(Error, "tickets", "certificates", "security");
                    return false;
                }

            }

        }

        #endregion


        #region (private) CSMSToAskForTheStationKey()

        /// <summary>
        /// The version of OCPP a CSMS is reached with right now - OCPP 2.1
        /// first -, or null where none is.
        /// </summary>
        private OCPPVersion? CSMSToAskForTheStationKey()
        {

            Boolean Connected(OCPPVersion Version)
                => Connections.Connections.Any(connection => connection.OCPPVersion == Version                         &&
                                                             ConnectionStates.TryGetValue(connection.Id, out var state) &&
                                                             state.Status == ConnectionStatus.Connected);

            return Connected(OCPPVersion.OCPP2_1)
                       ? OCPPVersion.OCPP2_1
                       : Connected(OCPPVersion.OCPP1_6)
                             ? OCPPVersion.OCPP1_6
                             : null;

        }

        #endregion

        #region AskForAStationKeyCertificate(Why)

        /// <summary>
        /// Ask the CSMS for the certificate of the station key - made where
        /// there is none -, in SignCertificate: of the type
        /// ChargingTicketCertificate over OCPP 2.1, over OCPP 1.6 as the
        /// security extension has it. A key with its certificate already is
        /// asked a new one for itself: the key stays.
        /// </summary>
        /// <param name="Why">Why it is asked for, for the log.</param>
        /// <returns>Whether the CSMS accepted the request, and what there is to say about it.</returns>
        public async Task<(Boolean Accepted, String Said)> AskForAStationKeyCertificate(String Why)
        {

            if (CSMSToAskForTheStationKey() is not OCPPVersion version)
                return (false, "This station is not connected to a CSMS right now, so there is nobody to ask for the certificate of its station key.");

            if (!TryEnsureStationKey(Why, false, out var error))
                return (false, error);

            var (identity, request) = CurrentStationKey();

            String csr;
            String keyId;

            if (request is not null)
            {
                csr    = request.CSR;
                keyId  = request.Id;
            }

            else
            {

                if (!TryLoadStationKey(identity, null, out var key, out var chain, out error))
                    return (false, error);

                using (key)
                {

                    foreach (var certificate in chain)
                        certificate.Dispose();

                    // The same key, and the subject it was certified for.
                    var signingRequest = new CertificateRequest(new X500DistinguishedName(identity!.Subject), key, HashAlgorithmName.SHA256);
                    signingRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));

                    csr    = signingRequest.CreateSigningRequestPem();
                    keyId  = KeyIdOf(key.ExportSubjectPublicKeyInfo());

                }

            }

            stationKeyAskedAt    = TimeProvider.GetUtcNow();
            stationKeyAskedOver  = version == OCPPVersion.OCPP2_1 ? "OCPP 2.1" : "OCPP 1.6";

            try
            {

                String? refused = null;

                if (version == OCPPVersion.OCPP2_1)
                {

                    var response = await cs02.OCPP.OUT.SignCertificate(
                                             new OCPPv2_1.CS.SignCertificateRequest(
                                                 SourceRouting.To(NetworkingNode_Id.CSMS),
                                                 Interlocked.Increment(ref stationKeyRequestIds),
                                                 csr,
                                                 OCPPv2_1.CertificateSigningUse.ChargingTicketCertificate
                                             )
                                         );

                    if (response.Status != OCPPv2_1.GenericStatus.Accepted)
                        refused = $"The CSMS answered {OCPPv2_1.GenericStatusExtensions.AsText(response.Status)}" +
                                  (response.StatusInfo is not null ? $" ({response.StatusInfo.ReasonCode}{(response.StatusInfo.AdditionalInfo is not null ? ": " + response.StatusInfo.AdditionalInfo : "")})" : "") +
                                  " to SignCertificate.";

                }

                else
                {

                    // OCPP 1.6 calls the next hop the central system; without a
                    // type, SignCertificate would ask for the charge point's own
                    // certificate.
                    var response = await cs01.OCPP.OUT.SignCertificate(
                                             new OCPPv1_6.CP.SignCertificateRequest(
                                                 SourceRouting.To(NetworkingNode_Id.CentralSystem),
                                                 csr,
                                                 CertificateType: OCPPv2_1.CertificateSigningUse.ChargingTicketCertificate.ToString()
                                             )
                                         );

                    if (response.Status != OCPPv1_6.GenericStatus.Accepted)
                        refused = $"The CSMS answered {response.Status} to SignCertificate.";

                }

                if (refused is not null)
                {
                    Log.Warning($"The certificate of the station key {keyId} was asked for over {stationKeyAskedOver}, as {Why}, and not promised: {refused} The key stays, and signs without one.",
                                "tickets", "certificates", "security");
                    return (false, refused);
                }

                Log.Notice($"The certificate of the station key {keyId} was asked for in SignCertificate over {stationKeyAskedOver}, as {Why}: the CSMS accepted the request, and CertificateSigned brings it.",
                           "tickets", "certificates", "security");

                return (true, $"The CSMS accepted the request for the station key {keyId}. Its certificate comes in CertificateSigned.");

            }
            catch (Exception e)
            {
                Log.Warning($"The certificate of the station key {keyId} could not be asked for, as {Why}: {e.Message}", "tickets", "certificates", "security");
                return (false, e.Message);
            }

        }

        #endregion

        #region NewStationKey(Why)

        /// <summary>
        /// Make a new station key, for somebody who asks for one: the keys
        /// before are switched off - kept, and taken out on the Client
        /// identities page -, a key that waited for its certificate is let go
        /// of, and the certificate of the new one is asked for where a CSMS can
        /// be asked. Until it comes, the challenge is signed without one.
        /// </summary>
        /// <param name="Why">Why, for the log.</param>
        /// <returns>The new key, or why there is none.</returns>
        public async Task<(String? KeyId, String Said)> NewStationKey(String Why)
        {

            SigningRequest? made;

            lock (stationKeyLock)
            {

                if (!TryMakeStationKey(Why, out made, out var error))
                    return (null, error);

                foreach (var before in Certificates.ByKind(StationKeyKind).Where(entry => entry.IsActive))
                    if (!Certificates.SetActive(before.Id, StationKeyKind, false, out _, out error))
                        Log.Warning($"The station key '{before.Id}' could not be switched off for the new one {made.Id}: {error}", "tickets", "certificates", "security");

                foreach (var waiting in Certificates.Requests.Where(request => request.Kind == StationKeyKind && request.Id != made.Id).ToArray())
                    Certificates.TryRemoveRequest(waiting.Id, out _, out _);

            }

            if (CSMSToAskForTheStationKey() is null)
                return (made.Id, $"The new station key {made.Id} signs from now on, without a certificate until a CSMS is asked for one.");

            var (accepted, said) = await AskForAStationKeyCertificate("a new key was made");

            return (made.Id, accepted
                                 ? $"The new station key {made.Id} signs from now on; its certificate was asked for. {said}"
                                 : $"The new station key {made.Id} signs from now on, without a certificate: {said}");

        }

        #endregion

        #region (private) CertifyStationKeyIfDue()

        /// <summary>
        /// Once a CSMS can be asked: the certificate of the station key - made
        /// where this station starts charges on tickets and has an id to sign
        /// with - where it has none, where it runs out within
        /// <see cref="RenewsDaysBefore"/> days, or where it names an extended
        /// key usage, which an app refuses; once a day at most.
        /// </summary>
        private async Task CertifyStationKeyIfDue()
        {

            try
            {

                var now = TimeProvider.GetUtcNow();

                if (stationKeyAskedAt is DateTimeOffset askedAt && now - askedAt < RenewsAtMostEvery)
                    return;

                var (identity, request) = CurrentStationKey();

                String why;

                if (identity is null && request is null)
                {

                    // A station that takes no tickets needs no key.
                    if (WhyNoTickets is not null || Operator.StationId is null)
                        return;

                    why = "this station starts charges on tickets and a CSMS accepted it";

                }

                else if (request is not null)
                    why = "its station key has no certificate yet";

                else if (identity!.NotAfter - now <= TimeSpan.FromDays(RenewsDaysBefore))
                    why = identity.NotAfter <= now
                              ? $"the certificate of its station key ran out on {identity.NotAfter:yyyy-MM-dd}"
                              : $"the certificate of its station key runs out on {identity.NotAfter:yyyy-MM-dd}, within {RenewsDaysBefore} days";

                else if (PurposesOf(identity!) is { Length: > 0 } purposes)
                    why = $"the certificate of its station key names an extended key usage ({String.Join(", ", purposes)}), " +
                           "which an app that checks it for no purpose refuses: the key only signs";

                else
                    return;

                await AskForAStationKeyCertificate(why);

            }
            catch (Exception e)
            {
                Log.Warning($"Whether the station key is to be certified could not be looked at: {e.Message}", "tickets", "certificates");
            }

        }

        #endregion

        #region (private) StationKeyCertificateBrought(Chain, Over, out Status, out Why)

        /// <summary>
        /// A certificate of the station key: taken into the certificate store,
        /// where it is put together with its key.
        /// </summary>
        /// <returns>Whether it was taken, and why not.</returns>
        private Boolean StationKeyCertificateBrought(IEnumerable<protocols.OCPP.Certificate>  Chain,
                                                     String                                   Over,
                                                     out String?                              ReasonCode,
                                                     out String?                              Why)
        {

            var pems = new List<String>();

            foreach (var certificate in Chain)
            {

                if (certificate.Parsed is not { } parsed)
                {
                    ReasonCode  = "InvalidCertificate";
                    Why         = "The certificate chain holds something that is no PEM encoded X.509 certificate.";
                    return false;
                }

                pems.Add(parsed.ExportCertificatePem());

            }

            if (pems.Count == 0)
            {
                ReasonCode  = "InvalidCertificate";
                Why         = "The certificate chain is empty.";
                return false;
            }

            if (!Certificates.TryAnswerRequest(String.Join("\n", pems), out var identity, out var keyId, out var warnings, out var error, out var notSaved))
            {
                ReasonCode  = notSaved ? "InternalError" : "InvalidCertificate";
                Why         = error;
                Log.Warning($"CertificateSigned over {Over} was rejected ({ReasonCode}): {error}", "tickets", "certificates", "security");
                return false;
            }

            if (identity is not null && identity.Kind != StationKeyKind)
                Log.Warning($"CertificateSigned over {Over} brought the certificate of the key {keyId}, which is {identity.Kind.WithArticle()} rather than the station key: it is kept as that.",
                            "tickets", "certificates", "security");

            else
                Log.Notice($"CertificateSigned over {Over} brought the certificate of the station key{(keyId is not null ? $" {keyId}" : "")}" +
                           (identity is not null ? $", issued by '{identity.Issuer}' until {identity.NotAfter:yyyy-MM-dd}" : "") +
                           (warnings.Count > 0 ? $" ({String.Join(" ", warnings)})" : "") +
                           ": the challenge to an app is signed with its chain from now on.",
                           "tickets", "certificates", "security");

            stationKeyAskedAt = null;

            ReasonCode  = null;
            Why         = null;
            return true;

        }

        #endregion

        #region (internal) AttachStationKey(ChargePoint)

        /// <summary>
        /// What the node of OCPP 1.6 answers of the station key that it answers
        /// of nothing else: ExtendedTriggerMessage. CertificateSigned goes
        /// through <see cref="StationKeyCertificateSigned"/>, which the one
        /// handler of the node asks first - see ChargingStation.Enrollment.cs.
        /// Over OCPP 2.1 see <see cref="CertificateSigned"/> and
        /// <see cref="SignCertificateTrigger"/>.
        /// </summary>
        internal void AttachStationKey(OCPPv1_6.TestChargePointNode ChargePoint)
        {

            ChargePoint.OCPP.IN.OnExtendedTriggerMessage += (timestamp, sender, connection, request, cancellationToken) => {

                // A certificate is asked over OCPP 1.6 for the station key alone.
                if (request.RequestedMessage != OCPPv1_6.MessageTrigger.SignChargePointCertificate)
                    return Task.FromResult(new OCPPv1_6.CP.ExtendedTriggerMessageResponse(request, OCPPv1_6.TriggerMessageStatus.NotImplemented));

                _ = Task.Run(() => AskForAStationKeyCertificate("its CSMS asked for it"));

                return Task.FromResult(new OCPPv1_6.CP.ExtendedTriggerMessageResponse(request, OCPPv1_6.TriggerMessageStatus.Accepted));

            };

        }

        #endregion

        #region (internal) StationKeyCertificateSigned(Request, IsEnrolled)

        /// <summary>
        /// A CertificateSigned of OCPP 1.6 that is the station key's - of the
        /// type ChargingTicketCertificate, or without a type and for no key a
        /// central system had this station make by EnrollCertificate - answered;
        /// null for any other.
        /// </summary>
        /// <param name="Request">The CertificateSigned.</param>
        /// <param name="IsEnrolled">Whether a key made by EnrollCertificate waits under its request id.</param>
        internal OCPPv1_6.CP.CertificateSignedResponse? StationKeyCertificateSigned(OCPPv1_6.CS.CertificateSignedRequest  Request,
                                                                                   Boolean                               IsEnrolled)
        {

            var ours = Request.CertificateType is String type
                           ? type == OCPPv2_1.CertificateSigningUse.ChargingTicketCertificate.ToString()
                           : !IsEnrolled;

            if (!ours)
                return null;

            return new OCPPv1_6.CP.CertificateSignedResponse(Request,
                                                             StationKeyCertificateBrought(Request.CertificateChain, "OCPP 1.6", out _, out _)
                                                                 ? OCPPv1_6.CertificateSignedStatus.Accepted
                                                                 : OCPPv1_6.CertificateSignedStatus.Rejected);

        }

        #endregion

        #region StationKeyJSON()

        /// <summary>
        /// The station key as GET /api/v1/tickets shows it: its public key, its
        /// certificate, and a warning where it has none.
        /// </summary>
        public JObject StationKeyJSON()
        {

            var key       = StationKey;
            var purposes  = key?.IsCertified == true && CurrentStationKey().Identity is CertificateEntry identity
                                ? PurposesOf(identity)
                                : [];

            return new JObject(
                       new JProperty("keyId",        key?.KeyId),
                       new JProperty("fingerprint",  key?.Fingerprint),
                       new JProperty("publicKey",    key?.PublicKey),
                       new JProperty("algorithm",    "ES256"),
                       new JProperty("subject",      key?.Subject),
                       new JProperty("certified",    key?.IsCertified ?? false),
                       new JProperty("certificate",  key?.IdentityId),
                       new JProperty("issuer",       key?.Issuer),
                       new JProperty("notAfter",     key?.NotAfter?.ToString("o")),
                       new JProperty("extendedKeyUsages", new JArray(purposes)),
                       new JProperty("askedAt",      stationKeyAskedAt?.ToString("o")),
                       new JProperty("askedOver",    stationKeyAskedOver),
                       new JProperty("warning",      key is null
                                                         ? Operator.StationId is null
                                                               ? $"This station has no id in the roaming networks ('{OperatorConfiguration.SectionName}.stationId'): it signs no challenge."
                                                               : "No station key was made yet: it is made when an app first asks for a challenge, or a CSMS for its certificate."
                                                         : key.IsCertified
                                                               ? purposes.Length > 0
                                                                     ? $"The certificate of the station key names an extended key usage ({String.Join(", ", purposes)}), which an app refuses: " +
                                                                        "the same key's certificate is asked for again, without one, when a CSMS accepts this station."
                                                               : key.NotAfter is DateTimeOffset notAfter && notAfter - TimeProvider.GetUtcNow() <= TimeSpan.FromDays(RenewsDaysBefore)
                                                                     ? $"The certificate of the station key runs out on {notAfter:yyyy-MM-dd}."
                                                                     : null
                                                               : "The station key is not certified: an app cannot follow its challenge to the CPO's root.")
                   );

        }

        #endregion

    }

}
