using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Coflnet.Sky.McConnect.Models;
using Coflnet.Sky.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using Coflnet.Kafka;

namespace Coflnet.Sky.McConnect
{
    /// <summary>
    /// Client service for mc connect aka acoount verify 
    /// </summary>
    public class ConnectService
    {
        private IServiceScopeFactory scopeFactory;
        private Kafka.KafkaCreator kafkaCreator;
        private IConfiguration config;
        private readonly string secret;
        public ConcurrentDictionary<string, MinecraftUuid> ToConnect = new ConcurrentDictionary<string, MinecraftUuid>();
        public ConcurrentDictionary<string, Challenge> Challenges = new();
        private ILogger<ConnectService> logger;
        private ProducerConfig producerConfig;

        private static Prometheus.Counter conAttempts = Prometheus.Metrics.CreateCounter("sky_mccon_attempts", "How many connection attempts were made within 10");


        /// <summary>
        /// Creates a new Instance of the <see cref="ConnectService"/>
        /// </summary>
        /// <param name="config"></param>
        /// <param name="scopeFactory"></param>
        /// <param name="logger"></param>
        /// <param name="kafkaCreator"></param>
        public ConnectService(
            IConfiguration config,
                    IServiceScopeFactory scopeFactory,
                    ILogger<ConnectService> logger,
                    Kafka.KafkaCreator kafkaCreator)
        {
            this.scopeFactory = scopeFactory;
            this.config = config;
            this.secret = config["TOKEN_SECRET"];
            Console.WriteLine("created new");
            this.logger = logger;


            producerConfig = new ProducerConfig
            {
                BootstrapServers = config["KAFKA_HOST"],
                LingerMs = 2
            };
            this.kafkaCreator = kafkaCreator;
        }

        /// <summary>
        /// Add a new <see cref="ConnectionRequest"/> to the service and db 
        /// </summary>
        /// <param name="db">The context tracking the user.</param>
        /// <param name="user">The user to add the id to</param>
        /// <param name="minecraftUuid">The uuid to add</param>
        /// <returns></returns>
        public async Task<ConnectionRequest> AddNewRequest(ConnectContext db, Models.User user, string minecraftUuid)
        {
            if (string.IsNullOrEmpty(minecraftUuid))
                throw new CoflnetException("uuid_is_null", "minecraftUuid is required");

            conAttempts.Inc();
            var account = user.Accounts.FirstOrDefault(a => a.AccountUuid == minecraftUuid);
            if (account == null)
            {
                account = new MinecraftUuid { AccountUuid = minecraftUuid };
                user.Accounts.Add(account);
            }
            account.LastRequestedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            ToConnect[minecraftUuid] = account;
            return new ConnectionRequest
            {
                IsConnected = account.Verified,
                Code = GetAmount(minecraftUuid, account.LastRequestedAt, account.Id)
            };
        }

        internal async Task<ChallengeReservationStatus> AddChallenge(Challenge challenge)
        {
            using (var scope = scopeFactory.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ConnectContext>();
                var reservation = await ReserveChallenge(db, challenge);
                if (reservation.Status == ChallengeReservationStatus.Conflict || reservation.Challenge.CompletedAt != default)
                    return reservation.Status;
                Challenges[challenge.AuctionUuid] = reservation.Challenge;
                return reservation.Status;
            }
        }

        internal static async Task<(ChallengeReservationStatus Status, Challenge Challenge)> ReserveChallenge(ConnectContext db, Challenge challenge)
        {
            challenge.Id = 0;
            challenge.BoughtBy = null;
            challenge.BoughtAt = default;
            challenge.CompletedAt = default;
            challenge.CreatedAt = DateTime.UtcNow;
            await db.Challenges.AddAsync(challenge);
            try
            {
                await db.SaveChangesAsync();
                return (ChallengeReservationStatus.Created, challenge);
            }
            catch (DbUpdateException)
            {
                db.Entry(challenge).State = EntityState.Detached;
                var existing = await db.Challenges.AsNoTracking()
                    .SingleOrDefaultAsync(c => c.AuctionUuid == challenge.AuctionUuid);
                if (existing == null)
                    throw;
                if (existing.UserId == challenge.UserId && existing.MinecraftUuid == challenge.MinecraftUuid)
                    return (ChallengeReservationStatus.Replay, existing);
                return (ChallengeReservationStatus.Conflict, existing);
            }
        }

        public async Task Setup()
        {
            Console.WriteLine("setting up");
            using (var scope = scopeFactory.CreateScope())
            {
                try
                {
                    var minTime = DateTime.UtcNow.Subtract(TimeSpan.FromMinutes(15));
                    var db = scope.ServiceProvider.GetRequiredService<ConnectContext>();
                    await db.Database.MigrateAsync();
                    Console.WriteLine("migrated");
                    ToConnect = new ConcurrentDictionary<string, MinecraftUuid>(await db.McIds
                        .Where(id => !id.Verified)
                        .Where(id => id.LastRequestedAt > minTime)
                        .ToDictionaryAsync(a => a.AccountUuid));
                    Challenges = new ConcurrentDictionary<string, Challenge>(await db.Challenges
                        .Where(c => c.CreatedAt > minTime && c.CompletedAt == default)
                        .ToDictionaryAsync(c => c.AuctionUuid));
                }
                catch (Exception e)
                {
                    Console.WriteLine(e.Message);
                    Console.WriteLine(e.StackTrace);
                }
            }
            await kafkaCreator.CreateTopicIfNotExist(config["TOPICS:VERIFIED"]);
            Console.WriteLine("done with setup");
        }

        public int GetAmount(string uuid, DateTime timeStamp, int conId)
        {
            var bytes = Encoding.UTF8.GetBytes(uuid.ToLower() + conId + timeStamp.RoundDown(TimeSpan.FromMinutes(10)).ToString() + secret);
            var hash = System.Security.Cryptography.SHA512.Create();
            return Math.Abs(BitConverter.ToInt32(hash.ComputeHash(bytes))) % 980 + 14;
        }

        internal async Task ValidatedLink(int linkId)
        {
            using (var scope = scopeFactory.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ConnectContext>();

                var account = await db.McIds.Include(id => id.User).FirstOrDefaultAsync(id => id.Id == linkId && id.User != null);
                if (account != null)
                {
                    var verified = await MarkVerified(db, account);
                    if (verified != null)
                        await ProduceEvent(verified);
                }
            }
        }

        private async Task<VerificationEvent> MarkVerified(ConnectContext db, MinecraftUuid account)
        {
            var existingCount = await db.McIds.CountAsync(id => id.AccountUuid == account.AccountUuid && id.Verified);
            var now = DateTime.UtcNow;
            var changed = await db.McIds.Where(id => id.Id == account.Id && id.User == account.User && !id.Verified)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(id => id.Verified, true)
                    .SetProperty(id => id.UpdatedAt, now)
                    .SetProperty(id => id.LastRequestedAt, id => id.LastRequestedAt < now.AddDays(-1) ? now : id.LastRequestedAt));
            return changed == 0 ? null : new VerificationEvent
            {
                MinecraftUuid = account.AccountUuid,
                UserId = account.User.ExternalId,
                ExistingConCount = existingCount
            };
        }

        internal virtual async Task ProduceEvent(VerificationEvent transactionEvent)
        {
            try
            {
                using (var p = kafkaCreator.BuildProducer<string, VerificationEvent>())
                {
                    await p.ProduceAsync(config["TOPICS:VERIFIED"], new Message<string, VerificationEvent>()
                    {
                        Value = transactionEvent,
                        Key = $"{transactionEvent.MinecraftUuid}-{transactionEvent.UserId}"
                    });
                }
                logger.LogInformation($"Produced verification event for {transactionEvent.MinecraftUuid} ({transactionEvent.UserId}) with {transactionEvent.ExistingConCount} existing connections");
            }
            catch (Exception e)
            {
                logger.LogError(e, "Trying to produce verification event");
            }
        }

        internal async Task Sold(SaveAuction item)
        {
            if (!Challenges.TryGetValue(item.Uuid, out Challenge challenge))
                return;
            var highestBidder = item.Bids?.OrderByDescending(b => b.Amount).FirstOrDefault();
            if (highestBidder == null || string.IsNullOrEmpty(highestBidder.Bidder)
                || highestBidder.Timestamp < challenge.CreatedAt || highestBidder.Timestamp > challenge.CreatedAt.AddMinutes(1))
                return;
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ConnectContext>();
            // A reservation can be consumed only once, including across replicas and Kafka redelivery.
            using var transaction = await db.Database.BeginTransactionAsync();
            var buyer = highestBidder.Bidder;
            var completed = await db.Challenges.Where(c => c.Id == challenge.Id && c.CompletedAt == default)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(c => c.BoughtBy, buyer)
                    .SetProperty(c => c.BoughtAt, highestBidder.Timestamp)
                    .SetProperty(c => c.CompletedAt, DateTime.UtcNow));
            if (completed == 0)
                return;
            // check if enough challenges completed
            var minTime = DateTime.UtcNow.Subtract(TimeSpan.FromDays(1));
            var challenges = await db.Challenges.Where(c => c.UserId == challenge.UserId && c.CompletedAt > minTime && c.BoughtBy != null).ToListAsync();
            var matching = challenges.Where(c => c.BoughtBy == buyer).ToList();
            if ((matching.Count < 3 || matching.Count <= challenges.Count / 2 && matching.Count < 5) && buyer != challenge.MinecraftUuid)
            {
                await transaction.CommitAsync();
                logger.LogInformation($"Challenge incomplete for {buyer} ({challenge.UserId}) connected as {challenge.MinecraftUuid} at {highestBidder.Timestamp} {matching.Count}/{challenges.Count}");
                return;
            }
            logger.LogInformation($"Challenge completed for {buyer} ({challenge.UserId}) connected as {challenge.MinecraftUuid} at {highestBidder.Timestamp}");
            var user = await db.Users.Where(u => u.ExternalId == challenge.UserId).Include(u => u.Accounts).FirstOrDefaultAsync();
            if (user == null)
                return;
            var minecraftUuid = user.Accounts.FirstOrDefault(a => a.AccountUuid == buyer);
            if (minecraftUuid == null)
            {
                minecraftUuid = new MinecraftUuid() { AccountUuid = buyer };
                user.Accounts.Add(minecraftUuid);
                await db.SaveChangesAsync();
            }
            var verified = await MarkVerified(db, minecraftUuid);
            await transaction.CommitAsync();
            if (verified != null)
                await ProduceEvent(verified);
        }
    }
}
