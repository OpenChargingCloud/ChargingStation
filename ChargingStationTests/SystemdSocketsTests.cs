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

using System.Net;
using System.Net.Sockets;
using System.Text;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Hermod;

using cloud.charging.open.protocols.WWCP.Node.Logging;
using cloud.charging.open.protocols.WWCP.Node.Systemd;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// The two listeners a charging station opens beside those of the node
    /// below - the display and the local app server - accept on the sockets
    /// systemd handed over for their ports, as the web interface, SSH and the
    /// charging station server do (WWCP_Node, socket activation).
    /// </summary>
    [TestFixture]
    public class SystemdSocketsTests
    {

        #region Data

        private String            directory  = "";
        private ChargingStation?  station;

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void MakeADirectory()
        {
            directory = TestStations.TemporaryDirectory("systemd-sockets");
        }

        [TearDown]
        public async Task TakeItAwayAgain()
        {

            if (station is not null)
                await station.DisposeAsync();

            station = null;

            TestStations.Remove(directory);

        }

        #endregion


        #region (private static) ListeningSocket() / PortOf(Socket) / FirstLineFrom(Port)

        /// <summary>
        /// A socket bound and listening, as systemd hands one over.
        /// </summary>
        private static Socket ListeningSocket()
        {

            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

            socket.Bind(new IPEndPoint(System.Net.IPAddress.Loopback, 0));
            socket.Listen(16);

            return socket;

        }

        private static IPPort PortOf(Socket Socket)
            => IPPort.Parse(((IPEndPoint) Socket.LocalEndPoint!).Port);

        private static async Task<String> FirstLineFrom(IPPort Port)
        {

            using var client   = new TcpClient(AddressFamily.InterNetwork);
            using var timeout  = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            await client.ConnectAsync(System.Net.IPAddress.Loopback, Port.ToUInt16(), timeout.Token);

            var stream = client.GetStream();

            await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nConnection: close\r\n\r\n"), timeout.Token);

            var buffer = new Byte[64];
            var read   = 0;

            while (read < buffer.Length)
            {

                var justRead = await stream.ReadAsync(buffer.AsMemory(read), timeout.Token);

                if (justRead == 0)
                    break;

                read += justRead;

                if (Array.IndexOf(buffer, (Byte) '\n', 0, read) >= 0)
                    break;

            }

            return Encoding.ASCII.GetString(buffer, 0, read).Split('\n')[0];

        }

        #endregion


        #region TheDisplayAndTheLocalApp_AcceptOnTheSocketsSystemdHandedOver()

        /// <summary>
        /// systemd holds the ports of the display and of the local app server:
        /// the station starts - binding neither port itself, which it could
        /// not -, both answer on the sockets handed over, the log says so, and
        /// neither socket is said to be left over.
        /// </summary>
        [Test]
        public async Task TheDisplayAndTheLocalApp_AcceptOnTheSocketsSystemdHandedOver()
        {

            using var display  = ListeningSocket();
            using var app      = ListeningSocket();

            station = TestStations.New(directory,
                                       TestStations.Offline,
                                       KioskPort:     PortOf(display),
                                       LocalAppPort:  PortOf(app));

            station.HandedOverSockets = new SystemdSockets([ new HandedOverSocket("display", display),
                                                             new HandedOverSocket("app",     app) ]);

            await station.Start();

            var displaySays  = await FirstLineFrom(PortOf(display));
            var appSays      = await FirstLineFrom(PortOf(app));
            var said         = station.Log.Recent(500).Where(entry => entry.Tags.Contains("systemd")).ToArray();

            Assert.Multiple(() => {

                Assert.That(displaySays, Does.StartWith("HTTP/1.1 "), "the display does not answer");
                Assert.That(appSays,     Does.StartWith("HTTP/1.1 "), "the local app server does not answer");

                Assert.That(said, Has.Some.Matches<LogEntry>(entry => entry!.Level == LogLevel.Notice &&
                                                                      entry.Message.StartsWith("The display accepts on the socket systemd handed over") &&
                                                                      entry.Message.Contains("'display'")));

                Assert.That(said, Has.Some.Matches<LogEntry>(entry => entry!.Level == LogLevel.Notice &&
                                                                      entry.Message.StartsWith("The local app server accepts on the socket systemd handed over") &&
                                                                      entry.Message.Contains("'app'")));

                Assert.That(said, Has.None.Matches<LogEntry>(entry => entry!.Level == LogLevel.Warning),
                            "a socket systemd handed over is said to be left over");

            });

        }

        #endregion


        #region TheDisplayAndTheLocalApp_WriteNothingBesideTheProgram()

        /// <summary>
        /// The APIs of the display and of the local app server keep whatever
        /// they write where the station keeps its accounts - as the node's own
        /// API does -, and not below the program: under systemd that is
        /// /opt/chargingstationcli, read-only behind ProtectSystem=strict, and
        /// a station that wrote there did not start.
        /// </summary>
        [Test]
        public void TheDisplayAndTheLocalApp_WriteNothingBesideTheProgram()
        {

            station = TestStations.New(directory,
                                       TestStations.Offline,
                                       LocalAppPort:  protocols.WWCP.Node.TestKit.TestPorts.Free());

            var accounts = Path.GetFullPath(station.AccountsPath);

            Assert.Multiple(() => {

                Assert.That(station.KioskAPI,     Is.Not.Null);
                Assert.That(station.LocalAppAPI,  Is.Not.Null);

                Assert.That(Path.GetFullPath(station.KioskAPI!.   LoggingPath), Does.StartWith(accounts), "the display writes beside the program");
                Assert.That(Path.GetFullPath(station.LocalAppAPI!.LoggingPath), Does.StartWith(accounts), "the local app server writes beside the program");

            });

        }

        #endregion

    }

}
