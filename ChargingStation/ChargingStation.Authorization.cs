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

using Newtonsoft.Json.Linq;

using cloud.charging.open.protocols.WWCP;
using cloud.charging.open.protocols.WWCP.NetworkingNode;

using cloud.charging.open.ChargingStation.Kiosk;
using cloud.charging.open.protocols.WWCP.Node.Connections;
using cloud.charging.open.protocols.OCPP.Node;
using cloud.charging.open.ChargingStation.RFID;

using OCPPv1_6 = cloud.charging.open.protocols.OCPPv1_6;
using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

#endregion

namespace cloud.charging.open.ChargingStation
{

    #region (enum) TokenAuthorization

    /// <summary>
    /// What this station's back end said of a card.
    /// </summary>
    public enum TokenAuthorization
    {

        /// <summary>
        /// Nobody was asked, and the card may start: this station connects to no
        /// back end at all and is on its own - or it cannot ask the one it
        /// connects to, and its operator said that a card may start a session then.
        /// </summary>
        NotAsked,

        /// <summary>
        /// Nobody could be asked: this station connects to a back end, and that one
        /// has not accepted it or is not connected right now - and its
        /// operator did not say that a card may start a session then.
        /// </summary>
        Offline,

        /// <summary>
        /// The back end accepted the card.
        /// </summary>
        Accepted,

        /// <summary>
        /// The back end answered, and not with "Accepted".
        /// </summary>
        Refused,

        /// <summary>
        /// The back end was asked and did not answer, or what came back was no
        /// answer to the question.
        /// </summary>
        Unanswered

    }

    #endregion


    /// <summary>
    /// A card is asked about before it starts anything: an OCPP Authorize to
    /// the back end in charge.
    /// </summary>
    /// <remarks>
    /// A UID is no authorization, and this station has none of its own to
    /// give: which cards may charge is the operator's to say, and the operator
    /// is at the other end of the connection. So a card held against a reader,
    /// and the UID a local app holds up, are sent to the back end this station
    /// is registered with - the primary of OCPP 2.1 where that one accepted
    /// it, else the primary of OCPP 1.6 - and start a session only where the
    /// answer is "Accepted".
    ///
    /// Only a start is asked about. The card that started a session stops it
    /// by being the same card, and whoever started a session has to be able to
    /// end it whatever the back end says by then.
    ///
    /// A station that connects to no back end at all is on its own, and lets a card
    /// start as it did before there was anybody to ask.
    ///
    /// A station that connects to one and cannot ask it - the line is down, or the
    /// back end has not accepted it - starts no card: one that did would
    /// charge for whoever pulled its network cable. Its operator may say
    /// otherwise, with "offlineCards": "allow" in the operator section, where
    /// being of use while offline matters more to them - what OCPP calls
    /// OfflineTxForUnknownIdEnabled.
    ///
    /// A back end that was asked and did not answer in time is turned away
    /// whatever the operator said: it is there, and did not say yes.
    /// </remarks>
    public partial class ChargingStation
    {

        #region Data

        /// <summary>
        /// How long a back end has to answer an Authorize: somebody is
        /// standing in front of the station with a card in their hand.
        /// </summary>
        public static readonly TimeSpan  AuthorizationTimeout  = TimeSpan.FromSeconds(10);

        #endregion


        #region (private) AuthorizeAtTheBackEnd(Token, CancellationToken)

        /// <summary>
        /// Ask the back end in charge whether the given card may charge.
        /// </summary>
        /// <param name="Token">The card.</param>
        /// <param name="CancellationToken">Ends the asking.</param>
        /// <returns>What it said, and for everything but "Accepted" and "NotAsked" the sentence that says so.</returns>
        private async Task<(TokenAuthorization Authorization, String? Why)> AuthorizeAtTheBackEnd(RFIDToken          Token,
                                                                                                  CancellationToken  CancellationToken)
        {

            // The node of the version the primary speaks - with a station
            // connected over both versions, the back end in charge of the
            // other node may not be asked about a card -, and otherwise the
            // node of OCPP 2.1 first, as everywhere else in this station.
            var registration = PrimaryNow() is (_, ConnectionEntry { OCPPVersion: OCPPVersion.OCPP1_6 })
                                   ? ReachableRegistrationOf(cs01) ?? ReachableRegistrationOf(cs02)
                                   : ReachableRegistrationOf(cs02) ?? ReachableRegistrationOf(cs01);

            if (registration is null)
            {

                // A station that connects to nobody has nobody to ask.
                if (!Connections.Connections.Any(connection => connection.AutoConnect))
                    return (TokenAuthorization.NotAsked, null);

                if (Operator.AllowsOfflineCards)
                {
                    Log.Notice($"Card {Token} was not asked about: this station cannot ask its back end right now, and its operator lets a card start then.", "rfid", "ocpp", "authorization");
                    return (TokenAuthorization.NotAsked, null);
                }

                Log.Notice($"Card {Token} was turned away: this station cannot ask its back end about it right now.", "rfid", "ocpp", "authorization");

                return (TokenAuthorization.Offline, "This station cannot reach its back end right now, and starts no card it cannot ask about.");

            }

            var backEnd = BackEndOf(registration);

            try
            {

                var (answered, status, problem) = registration.Version == "1.6"

                    ? Of(await OCPPv1_6.CP.IChargePointNodeExtensions.Authorize(
                                   cs01,
                                   OCPPv1_6.IdToken.Parse(Token.UID),
                                   Destination:        SourceRouting.To(registration.Destination),
                                   RequestTimeout:     AuthorizationTimeout,
                                   CancellationToken:  CancellationToken
                               ))

                    : Of(await OCPPv2_1.CS.IChargingStationNodeExtensions.Authorize(
                                   cs02,
                                   new OCPPv2_1.IdToken(Token.UID, OCPPv2_1.IdTokenType.ISO14443),
                                   Destination:        SourceRouting.To(registration.Destination),
                                   RequestTimeout:     AuthorizationTimeout,
                                   CancellationToken:  CancellationToken
                               ));

                if (!answered)
                {
                    Log.Warning($"Card {Token} was not authorized: {backEnd} did not answer the Authorize ({problem}).", "rfid", "ocpp", "authorization");
                    return (TokenAuthorization.Unanswered, $"{backEnd} did not answer whether this card may charge.");
                }

                if (status == "Accepted")
                {
                    Log.Info($"Card {Token} was accepted by {backEnd}.", "rfid", "ocpp", "authorization");
                    return (TokenAuthorization.Accepted, null);
                }

                Log.Notice($"Card {Token} was turned away by {backEnd}: {status}.", "rfid", "ocpp", "authorization");

                return (TokenAuthorization.Refused, $"This card may not charge here ({status}).");

            }
            catch (Exception e)
            {
                Log.Warning($"Card {Token} was not authorized: asking {backEnd} failed ({e.Message}).", "rfid", "ocpp", "authorization");
                return (TokenAuthorization.Unanswered, $"{backEnd} could not be asked whether this card may charge.");
            }

        }

        #endregion

        #region (private) ReachableRegistrationOf(Node)

        /// <summary>
        /// The registration of the given node with the back end in charge of
        /// it, where that one accepted the node and its connection is up.
        /// </summary>
        private Registration? ReachableRegistrationOf(AWWCPNetworkingNode Node)
        {

            var registration = PrimaryRegistrationOf(Node);

            return registration is { State: RegistrationState.Accepted } &&
                   ConnectionStates.TryGetValue(registration.Connection.Id, out var state) &&
                   state.Status == ConnectionStatus.Connected

                       ? registration
                       : null;

        }

        #endregion

        #region (private static) Of(Response)

        // What both versions' answers have to say, the same way.
        private static (Boolean Answered, String Status, String? Problem) Of(OCPPv1_6.CS.AuthorizeResponse Response)

            => Response.Result.ResultCode == cloud.charging.open.protocols.OCPP.ResultCode.OK
                   ? (true,  Response.IdTagInfo.Status.ToString(), null)
                   : (false, "", Response.Result.Description ?? Response.Result.ResultCode.ToString());

        private static (Boolean Answered, String Status, String? Problem) Of(OCPPv2_1.CSMS.AuthorizeResponse Response)

            => Response.Result.ResultCode == cloud.charging.open.protocols.OCPP.ResultCode.OK
                   ? (true,  Response.IdTokenInfo.Status.ToString(), null)
                   : (false, "", Response.Result.Description ?? Response.Result.ResultCode.ToString());

        #endregion


        #region PresentToken(ReaderId, EVSEId, UID, CancellationToken)

        /// <summary>
        /// Hold a card against one of this station's readers - and, where it
        /// would start a session, ask the back end first whether it may.
        /// </summary>
        /// <remarks>
        /// What TryPresentToken does, with the question in front of it. A card
        /// that stops its own session is not asked about, and neither is one
        /// that would be turned away here anyway: at a reader this station
        /// does not have, or an outlet that is out of service.
        /// </remarks>
        /// <param name="ReaderId">Which reader, or null when the station has only one.</param>
        /// <param name="EVSEId">Which EVSE, needed when the reader serves the whole station.</param>
        /// <param name="UID">The card.</param>
        /// <param name="CancellationToken">Ends the asking.</param>
        /// <returns>What happened, for the display to show - or why nothing happened.</returns>
        public async Task<(JObject? Result, String? Error)> PresentToken(String?            ReaderId,
                                                                         Byte?              EVSEId,
                                                                         String?            UID,
                                                                         CancellationToken  CancellationToken   = default)
        {

            if (TryReadCard   (ReaderId, UID,    out var token, out var reader, out _) &&
                TryResolveEVSE(reader,   EVSEId, out var evse,                  out _) &&
                IsInService(evse) &&
                !sessions.ContainsKey(evse.Id))
            {

                var (authorization, why) = await AuthorizeAtTheBackEnd(token, CancellationToken);

                if (authorization is TokenAuthorization.Refused or TokenAuthorization.Unanswered or TokenAuthorization.Offline)
                    return (null, why);

            }

            return TryPresentToken(ReaderId, EVSEId, UID, out var result, out var error)
                       ? (result, null)
                       : (null,   error);

        }

        #endregion

        #region StartLocally(EVSEId, UID, CancellationToken)

        /// <summary>
        /// Start a session for a local app, with the UID it holds up - once
        /// the back end said that card may charge.
        /// </summary>
        /// <remarks>
        /// What TryStartLocally does, with the question in front of it, and
        /// for the same reason as at a reader: the UID is asked about only
        /// where it could start something.
        /// </remarks>
        /// <param name="EVSEId">Which EVSE, or null when the station has only one.</param>
        /// <param name="UID">The card's UID, as a card reader would read it.</param>
        /// <param name="CancellationToken">Ends the asking.</param>
        /// <returns>What happened, including the handle to stop it with - or why nothing happened.</returns>
        public async Task<(JObject? Result, LocalAppRefusal Refusal, String? Error)> StartLocally(Byte?              EVSEId,
                                                                                                  String?            UID,
                                                                                                  CancellationToken  CancellationToken   = default)
        {

            if (RFIDToken.TryParse(UID, out var token, out _))
            {

                var evseId = EVSEId ?? (EVSEs.Count == 1 ? (Byte?) EVSEs.First().Id : null);
                var evse   = EVSEs.FirstOrDefault(candidate => candidate.Id == evseId);

                if (evse is not null && IsInService(evse) && !sessions.ContainsKey(evse.Id))
                {

                    var (authorization, why) = await AuthorizeAtTheBackEnd(token, CancellationToken);

                    if (authorization == TokenAuthorization.Refused)
                        return (null, LocalAppRefusal.NotAuthorized, why);

                    if (authorization == TokenAuthorization.Unanswered)
                        return (null, LocalAppRefusal.BackEndSilent, why);

                    if (authorization == TokenAuthorization.Offline)
                        return (null, LocalAppRefusal.Offline, why);

                }

            }

            return TryStartLocally(EVSEId, UID, out var result, out var refusal, out var error)
                       ? (result, refusal, null)
                       : (null,   refusal, error);

        }

        #endregion

    }

}
