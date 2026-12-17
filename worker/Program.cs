using System;
using System.Data.Common;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using Newtonsoft.Json;
using Npgsql;
using StackExchange.Redis;

namespace Worker
{
    public class Program
    {
        public static int Main(string[] args)
        {
            try
            {
                var pgsql = OpenDbConnection(DbConnectionString());
                var redisConn = OpenRedisConnection(RedisHost());
                var redis = redisConn.GetDatabase();

                // Keep alive is not implemented in Npgsql yet. This workaround was recommended:
                // https://github.com/npgsql/npgsql/issues/1214#issuecomment-235828359
                var keepAliveCommand = pgsql.CreateCommand();
                keepAliveCommand.CommandText = "SELECT 1";

                var definition = new { vote = "", voter_id = "" };
                while (true)
                {
                    // Slow down to prevent CPU spike, only query each 100ms
                    Thread.Sleep(100);

                    // Reconnect redis if down
                    if (redisConn == null || !redisConn.IsConnected) {
                        Console.WriteLine("Reconnecting Redis");
                        redisConn = OpenRedisConnection(RedisHost());
                        redis = redisConn.GetDatabase();
                    }
                    string json = redis.ListLeftPopAsync("votes").Result;
                    if (json != null)
                    {
                        var vote = JsonConvert.DeserializeAnonymousType(json, definition);
                        Console.WriteLine($"Processing vote for '{vote.vote}' by '{vote.voter_id}'");
                        // Reconnect DB if down
                        if (!pgsql.State.Equals(System.Data.ConnectionState.Open))
                        {
                            Console.WriteLine("Reconnecting DB");
                            pgsql = OpenDbConnection(DbConnectionString());
                        }
                        else
                        { // Normal +1 vote requested
                            UpdateVote(pgsql, vote.voter_id, vote.vote);
                        }
                    }
                    else
                    {
                        keepAliveCommand.ExecuteNonQuery();
                    }
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.ToString());
                return 1;
            }
        }

        private static string Env(string name, string fallback)
            => Environment.GetEnvironmentVariable(name) ?? fallback;

        private static string DbConnectionString()
        {
            var cs = $"Server={Env("DB_HOST", "db")};Port={Env("DB_PORT", "5432")};Database={Env("DB_NAME", "postgres")};" +
                     $"Username={Env("DB_USER", "postgres")};Password={Env("DB_PASSWORD", "postgres")};";
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DB_SSL_ROOT_CERT")))
            {
                cs += "SSL Mode=Require;Trust Server Certificate=false;";
            }
            return cs;
        }

        private static bool ValidateWithRoot(string rootCertPath, X509Certificate cert, X509Chain handshakeChain, SslPolicyErrors errors)
        {
            if (cert == null || (errors & (SslPolicyErrors.RemoteCertificateNotAvailable | SslPolicyErrors.RemoteCertificateNameMismatch)) != 0)
                return false;
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.ImportFromPemFile(rootCertPath);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            if (handshakeChain != null)
            {
                foreach (var element in handshakeChain.ChainElements)
                    chain.ChainPolicy.ExtraStore.Add(element.Certificate);
            }
            var ok = chain.Build(new X509Certificate2(cert));
            return ok;
        }

        private static string RedisHost() => Env("REDIS_HOST", "redis");

        private static bool RedisTls()
            => string.Equals(Env("REDIS_TLS", "false"), "true", StringComparison.OrdinalIgnoreCase);

        private static NpgsqlConnection OpenDbConnection(string connectionString)
        {
            NpgsqlConnection connection;

            while (true)
            {
                try
                {
                    connection = new NpgsqlConnection(connectionString);
                    var rootCert = Environment.GetEnvironmentVariable("DB_SSL_ROOT_CERT");
                    if (!string.IsNullOrEmpty(rootCert))
                    {
                        connection.UserCertificateValidationCallback = (sender, cert, chain, errors) =>
                            ValidateWithRoot(rootCert, cert, chain, errors);
                    }
                    connection.Open();
                    break;
                }
                catch (SocketException)
                {
                    Console.Error.WriteLine("Waiting for db");
                    Thread.Sleep(1000);
                }
                catch (DbException)
                {
                    Console.Error.WriteLine("Waiting for db");
                    Thread.Sleep(1000);
                }
            }

            Console.Error.WriteLine("Connected to db");

            var command = connection.CreateCommand();
            command.CommandText = @"CREATE TABLE IF NOT EXISTS votes (
                                        id VARCHAR(255) NOT NULL UNIQUE,
                                        vote VARCHAR(255) NOT NULL
                                    )";
            command.ExecuteNonQuery();

            return connection;
        }

        private static ConnectionMultiplexer OpenRedisConnection(string hostname)
        {
            // TLS needs the host name to validate the certificate, so only resolve to an IP for plaintext.
            // Use IP address to workaround https://github.com/StackExchange/StackExchange.Redis/issues/410
            var tls = RedisTls();
            var address = tls ? hostname : GetIp(hostname);
            var endpoint = $"{address}:{Env("REDIS_PORT", "6379")}" + (tls ? ",ssl=true" : "");
            Console.WriteLine($"Found redis at {address}");

            while (true)
            {
                try
                {
                    Console.Error.WriteLine("Connecting to redis");
                    return ConnectionMultiplexer.Connect(endpoint);
                }
                catch (RedisConnectionException)
                {
                    Console.Error.WriteLine("Waiting for redis");
                    Thread.Sleep(1000);
                }
            }
        }

        private static string GetIp(string hostname)
            => Dns.GetHostEntryAsync(hostname)
                .Result
                .AddressList
                .First(a => a.AddressFamily == AddressFamily.InterNetwork)
                .ToString();

        private static void UpdateVote(NpgsqlConnection connection, string voterId, string vote)
        {
            var command = connection.CreateCommand();
            try
            {
                command.CommandText = "INSERT INTO votes (id, vote) VALUES (@id, @vote)";
                command.Parameters.AddWithValue("@id", voterId);
                command.Parameters.AddWithValue("@vote", vote);
                command.ExecuteNonQuery();
            }
            catch (DbException)
            {
                command.CommandText = "UPDATE votes SET vote = @vote WHERE id = @id";
                command.ExecuteNonQuery();
            }
            finally
            {
                command.Dispose();
            }
        }
    }
}