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

#endregion

namespace cloud.charging.open.ChargingStation.Tickets
{

    /// <summary>
    /// A phone connected to the station's GATT service: what the driver of
    /// its Bluetooth gives the station to speak to it.
    /// </summary>
    public interface IBLEConnection
    {

        /// <summary>
        /// The ATT MTU agreed with the phone.
        /// </summary>
        Int32 MTU { get; }

        /// <summary>
        /// Indicate a value of a characteristic to the phone: done once the
        /// phone confirmed it.
        /// </summary>
        /// <param name="Characteristic">The characteristic's UUID.</param>
        /// <param name="Value">The value, of the MTU less three bytes at the most.</param>
        /// <param name="CancellationToken">Ends the wait.</param>
        Task IndicateAsync(Guid               Characteristic,
                           Byte[]             Value,
                           CancellationToken  CancellationToken = default);

    }


    /// <summary>
    /// What the station answers a write with: an ATT error code, or success.
    /// </summary>
    public enum BLEWriteStatus : Byte
    {

        /// <summary>Taken.</summary>
        Success                      = 0x00,

        /// <summary>No characteristic of the service a phone writes to.</summary>
        WriteNotPermitted            = 0x03,

        /// <summary>A nonce that is not 16 bytes, or a map of a length the station does not take.</summary>
        InvalidAttributeValueLength  = 0x0D,

        /// <summary>The station gives no challenge now (an application error of ATT).</summary>
        NoChallenge                  = 0x80,

        /// <summary>The station is still deciding on the map before (an application error of ATT).</summary>
        Busy                         = 0x81

    }


    /// <summary>
    /// The station's GATT service for a phone that hands over a charging
    /// ticket over BLE (white paper "Charging Tickets", section 10.7): the
    /// phone writes its nonce to Challenge and gets the station's challenge
    /// indicated there; it writes the map to Request, in pieces, and gets the
    /// answer indicated on Result.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every write is one with response, which is the flow control. The
    /// map's first piece begins with its length, four bytes, big-endian; the
    /// challenge and the answer are indicated framed the same way, in pieces
    /// of the MTU less three bytes - a challenge with its certificates does
    /// not fit one.
    /// </para>
    /// <para>
    /// A connection holds one challenge at a time: a new nonce takes the
    /// place of the one before, a map takes it, and the connection's end lets
    /// go of it.
    /// </para>
    /// </remarks>
    public sealed class BLETicketService
    {

        #region (private class) Peer

        private sealed class Peer(TicketConversation Conversation)
        {
            public TicketConversation    Conversation  { get; } = Conversation;
            public TicketFrameAssembler  Request       { get; } = new();
            public Lock                  Lock          { get; } = new();
            public Boolean               Deciding      { get; set; }
        }

        #endregion

        #region Data

        private readonly ChargingStation                            station;
        private readonly ConcurrentDictionary<IBLEConnection, Peer>  peers = new();

        #endregion

        #region Properties

        /// <summary>
        /// The phones connected.
        /// </summary>
        public Int32 Connected
            => peers.Count;

        #endregion

        #region Events

        /// <summary>
        /// A map was decided on, and its answer indicated - or not, where the
        /// phone was gone.
        /// </summary>
        public event Action<IBLEConnection, TicketExchange>?  OnExchange;

        #endregion

        #region Constructor(s)

        /// <summary>
        /// The BLE side of the given station.
        /// </summary>
        public BLETicketService(ChargingStation Station)
        {
            this.station = Station;
        }

        #endregion


        #region Connect(Connection) / Disconnect(Connection)

        /// <summary>
        /// A phone connected.
        /// </summary>
        public void Connect(IBLEConnection Connection)

            => PeerOf(Connection);

        /// <summary>
        /// A phone went: its challenge with it.
        /// </summary>
        public void Disconnect(IBLEConnection Connection)
        {
            if (peers.TryRemove(Connection, out var peer))
                peer.Conversation.Dispose();
        }

        #endregion

        #region Write(Connection, Characteristic, Value)

        /// <summary>
        /// A phone wrote a characteristic: what the write is answered with.
        /// What the station indicates for it follows the answer.
        /// </summary>
        /// <param name="Connection">The phone's connection.</param>
        /// <param name="Characteristic">The characteristic's UUID.</param>
        /// <param name="Value">What it wrote.</param>
        public BLEWriteStatus Write(IBLEConnection  Connection,
                                    Guid            Characteristic,
                                    Byte[]          Value)
        {

            var peer = PeerOf(Connection);

            #region Challenge: the phone's nonce

            if (Characteristic == TicketTransport.BLEChallenge)
            {

                if (Value.Length != TicketTransport.NonceLength)
                    return BLEWriteStatus.InvalidAttributeValueLength;

                Byte[]? signed;
                String? noChallenge;

                lock (peer.Lock)
                {

                    if (peer.Deciding)
                        return BLEWriteStatus.Busy;

                    peer.Request.Reset();

                    if (!peer.Conversation.TryChallenge(Value, out signed, out noChallenge))
                    {
                        station.Log.Warning($"A phone asked for a challenge over BLE, and this station gives none: {noChallenge}", "tickets");
                        return BLEWriteStatus.NoChallenge;
                    }

                }

                _ = IndicateAsync(Connection, TicketTransport.BLEChallenge, signed);

                return BLEWriteStatus.Success;

            }

            #endregion

            #region Request: a piece of the map

            if (Characteristic == TicketTransport.BLERequest)
            {

                Byte[]? map;

                lock (peer.Lock)
                {

                    if (peer.Deciding)
                        return BLEWriteStatus.Busy;

                    if (!peer.Request.TryAdd(Value, out map, out var notAMap))
                    {
                        station.Log.Warning($"A phone wrote no map over BLE: {notAMap}", "tickets");
                        return BLEWriteStatus.InvalidAttributeValueLength;
                    }

                    if (map is null)
                        return BLEWriteStatus.Success;

                    peer.Deciding = true;

                }

                _ = DecideAsync(Connection, peer, map);

                return BLEWriteStatus.Success;

            }

            #endregion

            return BLEWriteStatus.WriteNotPermitted;

        }

        #endregion


        #region (private) PeerOf(Connection)

        private Peer PeerOf(IBLEConnection Connection)

            => peers.GetOrAdd(Connection, _ => new Peer(new TicketConversation(station, "BLE")));

        #endregion

        #region (private) DecideAsync(Connection, Peer, Map)

        /// <summary>
        /// Decide on a map, after the write that completed it was answered, and
        /// indicate the answer on Result.
        /// </summary>
        private async Task DecideAsync(IBLEConnection  Connection,
                                       Peer            Peer,
                                       Byte[]          Map)
        {

            await Task.Yield();

            TicketExchange exchange;

            try
            {
                exchange = Peer.Conversation.Exchange(Map);
            }
            catch (Exception e)
            {
                station.Log.Warning($"A map handed over over BLE could not be decided on: {e.Message}", "tickets");
                exchange = new TicketExchange(TicketTransport.Answer("start", false, "Unknown"), Why: e.Message);
            }
            finally
            {
                lock (Peer.Lock)
                    Peer.Deciding = false;
            }

            await IndicateAsync(Connection, TicketTransport.BLEResult, exchange.Answer);

            try
            {
                OnExchange?.Invoke(Connection, exchange);
            }
            catch (Exception e)
            {
                station.Log.Warning($"A handler of a BLE exchange failed: {e.Message}", "tickets");
            }

        }

        #endregion

        #region (private) IndicateAsync(Connection, Characteristic, Value)

        /// <summary>
        /// Indicate the given bytes, framed, in pieces of the MTU less three
        /// bytes - each after the phone confirmed the one before.
        /// </summary>
        private async Task IndicateAsync(IBLEConnection  Connection,
                                         Guid            Characteristic,
                                         Byte[]          Value)
        {

            await Task.Yield();

            try
            {
                foreach (var frame in TicketTransport.Frames(Value, Connection.MTU))
                    await Connection.IndicateAsync(Characteristic, frame);
            }
            catch (Exception e)
            {
                station.Log.Info($"A phone was not told over BLE what it was to be told: {e.Message}", "tickets");
            }

        }

        #endregion

    }

}
