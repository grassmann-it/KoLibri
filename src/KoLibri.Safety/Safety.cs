using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KoLibri.Safety
{
    internal interface ITransactionalGuard
    {
        ValueTask<(GuardDecision Decision, Action? Rollback)> CheckWithRollbackAsync(GuardedAction action, Guid scope, CancellationToken cancellationToken);
    }

    /// <summary>Kombiniert mehrere Guards; der erste Deny gewinnt.</summary>
    public sealed class CompositeGuard : IActionGuard, ITransactionalGuard
    {
        private readonly IActionGuard[] _guards;

        public CompositeGuard(params IActionGuard[] guards)
        {
            ArgumentNullException.ThrowIfNull(guards);
            _guards = guards.Where(g => g is not null).ToArray();
        }

        public async ValueTask<GuardDecision> CheckAsync(GuardedAction action, CancellationToken cancellationToken)
            => (await CheckWithRollbackAsync(action, Guid.NewGuid(), cancellationToken).ConfigureAwait(false)).Decision;

        ValueTask<(GuardDecision Decision, Action? Rollback)> ITransactionalGuard.CheckWithRollbackAsync(GuardedAction action, Guid scope, CancellationToken cancellationToken)
            => CheckWithRollbackAsync(action, scope, cancellationToken);

        private async ValueTask<(GuardDecision Decision, Action? Rollback)> CheckWithRollbackAsync(
            GuardedAction action, Guid scope, CancellationToken cancellationToken)
        {
            List<Action>? rollbacks = null;
            var allowed = false;
            try
            {
                foreach (var guard in _guards)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (decision, rollback) = guard is ITransactionalGuard transactional
                        ? await transactional.CheckWithRollbackAsync(action, scope, cancellationToken).ConfigureAwait(false)
                        : (await guard.CheckAsync(action, cancellationToken).ConfigureAwait(false), null);
                    if (!decision.Allowed) return (decision, null);
                    if (rollback is not null) (rollbacks ??= new()).Add(rollback);
                }
                cancellationToken.ThrowIfCancellationRequested();
                allowed = true;
                return (GuardDecision.Allow, rollbacks is null ? null : Rollback);
            }
            finally
            {
                if (!allowed) Rollback();
            }

            void Rollback()
            {
                if (rollbacks is null) return;
                for (var index = rollbacks.Count - 1; index >= 0; index--)
                    rollbacks[index]();
            }
        }

        public async ValueTask CompletedAsync(GuardedAction action, bool succeeded, CancellationToken cancellationToken)
        {
            List<Exception>? failures = null;
            foreach (var guard in _guards)
            {
                try { await guard.CompletedAsync(action, succeeded, cancellationToken).ConfigureAwait(false); }
                catch (Exception exception) { (failures ??= new()).Add(exception); }
            }
            if (failures is not null) throw new AggregateException("A guard failed after the action.", failures);
        }
    }

    // --- Rechte / Grants (heute LibKolibri.Access) -----------------------------------------
    [Flags]
    public enum Rights { None = 0, Read = 1, Adventure = 2, Consume = 4, MallBuy = 8, ShopChange = 16, SendMail = 32, RawPost = 64, All = 127 }

    public sealed record Grant(string Subject, AccountId Account, Rights Rights, DateTimeOffset? ExpiresAt)
    {
        public long? MeatPerDay { get; init; }
        public int? TurnsPerDay { get; init; }
    }

    public interface IGrantStore
    {
        Task<IReadOnlyList<Grant>> ListAsync(CancellationToken cancellationToken);
        Task SaveAsync(Grant grant, CancellationToken cancellationToken);
        Task RevokeAsync(string subject, AccountId account, CancellationToken cancellationToken);
    }

    public sealed class JsonGrantStore : IGrantStore
    {
        private readonly string _path;
        private readonly SemaphoreSlim _gate = new(1, 1);

        public JsonGrantStore(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            _path = Path.GetFullPath(path);
        }

        public async Task<IReadOnlyList<Grant>> ListAsync(CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { return Load(); }
            finally { _gate.Release(); }
        }

        public async Task SaveAsync(Grant grant, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(grant);
            ArgumentException.ThrowIfNullOrWhiteSpace(grant.Subject);
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var fileLock = Json.Lock(_path);
                var grants = Load().Where(g => !Same(g, grant.Subject, grant.Account)).Append(grant).ToList();
                Store(grants);
            }
            finally { _gate.Release(); }
        }

        public async Task RevokeAsync(string subject, AccountId account, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var fileLock = Json.Lock(_path);
                Store(Load().Where(g => !Same(g, subject, account)).ToList());
            }
            finally { _gate.Release(); }
        }

        private static bool Same(Grant grant, string subject, AccountId account)
            => string.Equals(grant.Subject, subject, StringComparison.Ordinal)
               && string.Equals(grant.Account.Value, account.Value, StringComparison.OrdinalIgnoreCase);

        private sealed record Row(string Subject, string Account, Rights Rights, DateTimeOffset? ExpiresAt, long? MeatPerDay, int? TurnsPerDay);

        private List<Grant> Load()
        {
            var rows = Json.ReadList<Row>(_path, Json.Options);
            return rows.Select(r => new Grant(r.Subject, new AccountId(r.Account), r.Rights, r.ExpiresAt)
            {
                MeatPerDay = r.MeatPerDay,
                TurnsPerDay = r.TurnsPerDay
            }).ToList();
        }

        private void Store(List<Grant> grants)
        {
            var rows = grants.Select(g => new Row(g.Subject, g.Account.Value, g.Rights, g.ExpiresAt, g.MeatPerDay, g.TurnsPerDay)).ToList();
            Json.WriteAtomic(_path, JsonSerializer.Serialize(rows, Json.Options));
        }
    }

    /// <summary>Lehnt Aktionen ab, für die der Subject keinen Grant hat (heute AccessGate).</summary>
    public sealed class GrantGuard : IActionGuard, ITransactionalGuard
    {
        private readonly string _subject;
        private readonly IGrantStore _grants;
        private readonly UsageLedger _ledger;

        public GrantGuard(string subject, IGrantStore grants, UsageLedger ledger)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(subject);
            _subject = subject;
            _grants = grants ?? throw new ArgumentNullException(nameof(grants));
            _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        }

        public async ValueTask<GuardDecision> CheckAsync(GuardedAction action, CancellationToken cancellationToken)
            => (await CheckWithRollbackAsync(action, Guid.NewGuid(), cancellationToken).ConfigureAwait(false)).Decision;

        ValueTask<(GuardDecision Decision, Action? Rollback)> ITransactionalGuard.CheckWithRollbackAsync(GuardedAction action, Guid scope, CancellationToken cancellationToken)
            => CheckWithRollbackAsync(action, scope, cancellationToken);

        private async ValueTask<(GuardDecision Decision, Action? Rollback)> CheckWithRollbackAsync(GuardedAction action, Guid scope, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(action);
            var now = DateTimeOffset.UtcNow;
            var grant = (await _grants.ListAsync(cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(g => string.Equals(g.Subject, _subject, StringComparison.Ordinal)
                                     && string.Equals(g.Account.Value, action.Account.Value, StringComparison.OrdinalIgnoreCase)
                                     && (g.ExpiresAt is null || g.ExpiresAt > now));
            if (grant is null) return (GuardDecision.Deny($"'{_subject}' has no grant for account '{action.Account}'."), null);
            var needed = Needed(action.Kind);
            if ((grant.Rights & needed) != needed)
                return (GuardDecision.Deny($"'{_subject}' may not do {action.Kind} on '{action.Account}' (needs {needed})."), null);
            cancellationToken.ThrowIfCancellationRequested();
            return _ledger.Reserve(action, scope, grant.MeatPerDay, grant.TurnsPerDay);
        }

        public ValueTask CompletedAsync(GuardedAction action, bool succeeded, CancellationToken cancellationToken)
        {
            _ledger.Settle(action, succeeded);
            return ValueTask.CompletedTask;
        }

        internal static Rights Needed(GuardedActionKind kind) => kind switch
        {
            GuardedActionKind.Adventure or GuardedActionKind.Fight or GuardedActionKind.Choice => Rights.Adventure,
            GuardedActionKind.Use or GuardedActionKind.Consume or GuardedActionKind.Cast or GuardedActionKind.Rest or GuardedActionKind.Equip => Rights.Consume,
            GuardedActionKind.MallBuy => Rights.MallBuy,
            GuardedActionKind.ShopChange => Rights.ShopChange,
            GuardedActionKind.SendMail => Rights.SendMail,
            _ => Rights.RawPost
        };
    }

    // --- Budgets / Ledger ------------------------------------------------------------------
    public sealed record Budget(AccountId Account, long MeatPerDay, int? TurnsPerDay = null, long? MaxUnitPrice = null);

    /// <summary>Verbrauch je Konto und KoL-Tag, dateibasiert, über Prozesse hinweg (heute UsageLedger + SharedMallSpendLedger).</summary>
    public sealed class UsageLedger
    {
        private readonly string _path;
        // Composite guards can share one file through separate ledger instances. The same action
        // owns just one reservation in that file and each guard still checks its own limits.
        private static readonly ConditionalWeakTable<GuardedAction, ReservationId> Reservations = new();
        private readonly Func<DateTimeOffset> _now;

        public UsageLedger(string path) : this(path, () => DateTimeOffset.UtcNow) { }

        internal UsageLedger(string path, Func<DateTimeOffset> now)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            _path = Path.GetFullPath(path);
            _now = now;
        }

        public long MeatSpentToday(AccountId account) => Read(account).Meat;
        public int TurnsSpentToday(AccountId account) => Read(account).Turns;

        public void Record(AccountId account, long meat, int turns)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(meat);
            ArgumentOutOfRangeException.ThrowIfNegative(turns);
            using var fileLock = Json.Lock(_path);
            var map = LoadToday(out var day);
            var key = Key(day, account);
            var current = Current(map, key);
            map[key] = current with { Meat = checked(current.Meat + meat), Turns = checked(current.Turns + turns) };
            Save(map);
        }

        internal (GuardDecision Decision, Action? Rollback) Reserve(GuardedAction action, Guid scope, long? meatLimit, int? turnLimit)
        {
            var meat = Math.Max(0, action.Meat);
            var turns = action.Kind == GuardedActionKind.Adventure ? Math.Max(1, action.Quantity) : 0;
            if (meat == 0 && turns == 0) return (GuardDecision.Allow, null);

            var id = Reservations.GetValue(action, _ => new ReservationId(Guid.NewGuid())).Value;
            using var fileLock = Json.Lock(_path);
            var map = LoadToday(out var day);
            var key = Key(day, action.Account);
            var current = Current(map, key);
            var holds = current.Holds ?? new();
            var exists = holds.TryGetValue(id, out var reservation);
            if (exists && reservation!.Scope != scope)
                return (GuardDecision.Deny("This action already has an active reservation."), null);
            var usedMeat = checked(current.Meat + holds.Where(h => h.Key != id).Sum(h => h.Value.Meat));
            var usedTurns = checked(current.Turns + holds.Where(h => h.Key != id).Sum(h => h.Value.Turns));
            if (meat > 0 && (meat > (meatLimit ?? long.MaxValue) || usedMeat > (meatLimit ?? long.MaxValue) - meat))
                return (GuardDecision.Deny($"Daily Meat budget for '{action.Account}' would be exceeded ({usedMeat} spent or reserved, {meat} requested)."), null);
            if (turns > 0 && (turns > (turnLimit ?? int.MaxValue) || usedTurns > (turnLimit ?? int.MaxValue) - turns))
                return (GuardDecision.Deny($"Daily turn budget for '{action.Account}' would be exceeded ({usedTurns} spent or reserved, {turns} requested)."), null);
            if (exists) return (GuardDecision.Allow, null);
            holds.Add(id, new Hold(scope, meat, turns, day));
            map[key] = current with { Holds = holds };
            Save(map);
            return (GuardDecision.Allow, () => Settle(action, succeeded: false, scope));
        }

        internal void Settle(GuardedAction action, bool succeeded, Guid? scope = null)
        {
            if (!Reservations.TryGetValue(action, out var id)) return;
            using var fileLock = Json.Lock(_path);
            var map = LoadToday(out _);
            foreach (var (key, row) in map)
            {
                if (row.Holds is null || !row.Holds.TryGetValue(id.Value, out var cost)
                    || (scope is not null && scope != cost.Scope)) continue;
                row.Holds.Remove(id.Value);
                map[key] = succeeded
                    ? row with { Meat = checked(row.Meat + cost.Meat), Turns = checked(row.Turns + cost.Turns) }
                    : row;
                Save(map);
                break;
            }
        }

        private sealed record ReservationId(Guid Value);
        /// <summary>A reservation and the KoL day it was made on (null in files written before this field).</summary>
        private sealed record Hold(Guid Scope, long Meat, int Turns, string? Day = null);
        private sealed record Usage(long Meat, int Turns, Dictionary<Guid, Hold>? Holds = null);

        private Usage Read(AccountId account)
        {
            using var fileLock = Json.Lock(_path);
            return Current(Load(), Key(KolDay(_now()), account));
        }

        private static Usage Current(Dictionary<string, Usage> map, string key) => map.GetValueOrDefault(key) ?? new Usage(0, 0);

        private Dictionary<string, Usage> LoadToday(out string day)
        {
            var map = Load();
            day = KolDay(_now());
            var prefix = day + "|";
            // Carry open reservations forward, so a send that started just before rollover still counts and can be
            // settled. A hold made before yesterday belongs to a process that ended without settling (crash, kill);
            // it is dropped so it cannot block the account for good.
            var yesterday = KolDay(_now().AddDays(-1));
            foreach (var (stale, usage) in map.Where(row => !row.Key.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            {
                map.Remove(stale);
                if (usage.Holds is not { Count: > 0 }) continue;
                var separator = stale.IndexOf('|');
                if (separator < 0) continue;
                var key = prefix + stale[(separator + 1)..];
                var current = Current(map, key);
                var holds = current.Holds ?? new();
                var staleDay = stale[..separator];
                foreach (var (id, hold) in usage.Holds)
                {
                    var made = hold.Day ?? staleDay;
                    if (string.CompareOrdinal(made, yesterday) < 0) continue;
                    holds[id] = hold with { Day = made };
                }
                if (holds.Count == 0) continue;
                map[key] = current with { Holds = holds };
            }
            return map;
        }

        private Dictionary<string, Usage> Load()
        {
            try
            {
                return Json.Read<Dictionary<string, Usage>>(_path, Json.Options) ?? new();
            }
            catch (JsonException exception)
            {
                throw new InvalidOperationException($"The usage ledger '{_path}' is damaged; refusing to guess the spend.", exception);
            }
        }

        private void Save(Dictionary<string, Usage> map) => Json.WriteAtomic(_path, JsonSerializer.Serialize(map, Json.Options));

        private static string Key(string day, AccountId account) => $"{day}|{account.Value.ToLowerInvariant()}";

        /// <summary>The KoL day rolls over at 03:30 UTC (20:30 Arizona).</summary>
        internal static string KolDay(DateTimeOffset now)
            => now.UtcDateTime.AddMinutes(-210).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    }

    public sealed class BudgetGuard : IActionGuard, ITransactionalGuard
    {
        private readonly IReadOnlyList<Budget> _budgets;
        private readonly UsageLedger _ledger;

        public BudgetGuard(IReadOnlyList<Budget> budgets, UsageLedger ledger)
        {
            _budgets = budgets ?? throw new ArgumentNullException(nameof(budgets));
            _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        }

        public ValueTask<GuardDecision> CheckAsync(GuardedAction action, CancellationToken cancellationToken)
            => ValueTask.FromResult(CheckWithRollback(action, Guid.NewGuid(), cancellationToken).Decision);

        ValueTask<(GuardDecision Decision, Action? Rollback)> ITransactionalGuard.CheckWithRollbackAsync(GuardedAction action, Guid scope, CancellationToken cancellationToken)
            => ValueTask.FromResult(CheckWithRollback(action, scope, cancellationToken));

        private (GuardDecision Decision, Action? Rollback) CheckWithRollback(GuardedAction action, Guid scope, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(action);
            cancellationToken.ThrowIfCancellationRequested();
            var budget = _budgets.FirstOrDefault(b => string.Equals(b.Account.Value, action.Account.Value, StringComparison.OrdinalIgnoreCase));
            // Per line, not the average: one dear store must not hide behind cheap ones. Without line prices the
            // average is the only check left.
            if (budget?.MaxUnitPrice is { } max && action.Kind == GuardedActionKind.MallBuy && action.Quantity > 0
                && (action.MaxUnitPrice is { } highest ? highest > max
                    : max <= 0 || action.Meat / action.Quantity > max
                        || (action.Meat / action.Quantity == max && action.Meat % action.Quantity > 0)))
                return (GuardDecision.Deny($"Budget: at most {max} Meat per unit."), null);
            return _ledger.Reserve(action, scope, budget?.MeatPerDay, budget?.TurnsPerDay);
        }

        public ValueTask CompletedAsync(GuardedAction action, bool succeeded, CancellationToken cancellationToken)
        {
            _ledger.Settle(action, succeeded);
            return ValueTask.CompletedTask;
        }
    }

    // --- Freigaben (Approval-Token) --------------------------------------------------------
    public sealed record ApprovalToken(string Value, GuardedAction Action, DateTimeOffset ExpiresAt);

    /// <summary>
    /// Verlangt für ausgewählte Aktionsarten ein vorher ausgestelltes Token.
    /// Das Token bindet den Pfad und die Aktionsdaten, bei SendMail, RawPost, ShopChange und Other auch die Summary.
    /// </summary>
    public sealed class ApprovalGuard : IActionGuard, ITransactionalGuard
    {
        private readonly IReadOnlySet<GuardedActionKind> _kinds;
        private readonly TimeSpan _lifetime;
        private readonly object _gate = new();
        private readonly Dictionary<string, ApprovalToken> _issued = new(StringComparer.Ordinal);
        private readonly List<ApprovalToken> _presented = new();

        public ApprovalGuard(IReadOnlySet<GuardedActionKind> requireApprovalFor, TimeSpan tokenLifetime)
        {
            _kinds = requireApprovalFor ?? throw new ArgumentNullException(nameof(requireApprovalFor));
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(tokenLifetime, TimeSpan.Zero);
            _lifetime = tokenLifetime;
        }

        public ApprovalToken Issue(GuardedAction action)
        {
            ArgumentNullException.ThrowIfNull(action);
            lock (_gate)
            {
                var now = DateTimeOffset.UtcNow;
                RemoveExpiredIssued(now);
                var token = new ApprovalToken(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(), action, now + _lifetime);
                _issued[token.Value] = token;
                return token;
            }
        }

        /// <summary>Hinterlegt ein Token für die nächste passende Aktion dieses Kontos.</summary>
        public void Present(string token)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(token);
            lock (_gate)
            {
                RemoveExpiredIssued(DateTimeOffset.UtcNow);
                if (!_issued.Remove(token.Trim(), out var issued))
                    throw new ArgumentException("Unknown or already used approval token.", nameof(token));
                _presented.Add(issued);
            }
        }

        public ValueTask<GuardDecision> CheckAsync(GuardedAction action, CancellationToken cancellationToken)
            => ValueTask.FromResult(CheckWithRollback(action, cancellationToken).Decision);

        ValueTask<(GuardDecision Decision, Action? Rollback)> ITransactionalGuard.CheckWithRollbackAsync(GuardedAction action, Guid scope, CancellationToken cancellationToken)
            => ValueTask.FromResult(CheckWithRollback(action, cancellationToken));

        private (GuardDecision Decision, Action? Rollback) CheckWithRollback(GuardedAction action, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(action);
            cancellationToken.ThrowIfCancellationRequested();
            if (!_kinds.Contains(action.Kind)) return (GuardDecision.Allow, null);
            lock (_gate)
            {
                var now = DateTimeOffset.UtcNow;
                _presented.RemoveAll(t => t.ExpiresAt <= now);
                var match = _presented.FirstOrDefault(t => Covers(t.Action, action));
                if (match is null)
                    return (GuardDecision.Deny($"{action.Kind} on '{action.Account}' needs an approval token: {action.Summary}"), null);
                _presented.Remove(match); // one token, one action
                return (GuardDecision.Allow, () => Restore(match));
            }
        }

        public ValueTask CompletedAsync(GuardedAction action, bool succeeded, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;

        private void Restore(ApprovalToken token)
        {
            lock (_gate)
            {
                if (token.ExpiresAt > DateTimeOffset.UtcNow)
                    _presented.Add(token);
            }
        }

        private void RemoveExpiredIssued(DateTimeOffset now)
        {
            foreach (var key in _issued.Where(entry => entry.Value.ExpiresAt <= now).Select(entry => entry.Key).ToArray())
                _issued.Remove(key);
        }

        private static bool Covers(GuardedAction approved, GuardedAction actual)
            => string.Equals(approved.Account.Value, actual.Account.Value, StringComparison.OrdinalIgnoreCase)
               && approved.Kind == actual.Kind
               && approved.Item == actual.Item
               && (approved.Quantity <= 0 ? actual.Quantity <= 0 : actual.Quantity <= approved.Quantity)
               && (approved.Meat <= 0 ? actual.Meat <= 0 : actual.Meat <= approved.Meat)
               && string.Equals(approved.Binding, actual.Binding, StringComparison.Ordinal)
               && string.Equals(approved.Path, actual.Path, StringComparison.Ordinal)
               && (approved.MaxUnitPrice is { } limit ? actual.MaxUnitPrice is { } price && price <= limit
                   : approved.Kind != GuardedActionKind.MallBuy || actual.MaxUnitPrice is null)
               && (approved.Kind is not (GuardedActionKind.SendMail or GuardedActionKind.RawPost or GuardedActionKind.ShopChange or GuardedActionKind.Other)
                   || string.Equals(approved.Summary, actual.Summary, StringComparison.Ordinal));
    }

    // --- Audit -----------------------------------------------------------------------------
    public sealed record AuditEntry(long Sequence, DateTimeOffset At, AccountId Account, string Kind, string Summary, string Hash, string PreviousHash);

    /// <summary>JSONL-Journal mit Hash-Kette. Hängt sich an KolibriEvents und an den Guard.</summary>
    public sealed class AuditJournal : IActionGuard, IDisposable
    {
        private const string Genesis = "0000000000000000000000000000000000000000000000000000000000000000";
        private readonly string _path;
        private readonly object _gate = new();
        private readonly List<KolibriEvents> _attached = new();
        private bool _disposed;

        public AuditJournal(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            _path = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        }

        public void Attach(KolibriEvents events)
        {
            ArgumentNullException.ThrowIfNull(events);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                events.FightEnded += OnFightEnded;
                events.ItemAcquired += OnItemAcquired;
                _attached.Add(events);
            }
        }

        public IReadOnlyList<AuditEntry> Read(DateTimeOffset? since = null)
        {
            lock (_gate)
            {
                using var fileLock = Json.Lock(_path);
                var all = ReadAll();
                return since is { } from ? all.Where(e => e.At >= from).ToArray() : all;
            }
        }

        /// <summary>Prüft die Hash-Kette; liefert die erste kaputte Sequenz oder null.</summary>
        public long? Verify()
        {
            lock (_gate)
            {
                using var fileLock = Json.Lock(_path);
                var previous = Genesis;
                long expected = 1;
                foreach (var entry in ReadAll())
                {
                    if (entry.Sequence != expected || entry.PreviousHash != previous || entry.Hash != HashOf(entry with { Hash = "" }))
                        return entry.Sequence;
                    previous = entry.Hash;
                    expected++;
                }
                return null;
            }
        }

        public ValueTask<GuardDecision> CheckAsync(GuardedAction action, CancellationToken cancellationToken)
        {
            Append(action.Account, $"{action.Kind}:requested", action.Summary);
            return ValueTask.FromResult(GuardDecision.Allow);
        }

        public ValueTask CompletedAsync(GuardedAction action, bool succeeded, CancellationToken cancellationToken)
        {
            Append(action.Account, $"{action.Kind}:{(succeeded ? "completed" : "failed")}", action.Summary);
            return ValueTask.CompletedTask;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                foreach (var events in _attached)
                {
                    events.FightEnded -= OnFightEnded;
                    events.ItemAcquired -= OnItemAcquired;
                }
                _attached.Clear();
            }
        }

        private void OnFightEnded(object? sender, FightEndedEventArgs e)
            => Append(e.Account, "FightEnded", $"{e.Result.Outcome} against {e.Result.MonsterName} in {e.Result.Rounds.Count} rounds, {e.Result.Meat} Meat");

        private void OnItemAcquired(object? sender, ItemAcquiredEventArgs e)
            => Append(e.Account, "ItemAcquired", $"{e.Item.Quantity} x {e.Item.Name} ({e.Item.Item.Id}) from {e.Source}");

        private void Append(AccountId account, string kind, string summary)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                using var fileLock = Json.Lock(_path);
                using var stream = new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
                var last = ReadLastRow(stream);
                var entry = new AuditEntry(checked((last?.Seq ?? 0) + 1), DateTimeOffset.UtcNow, account, kind, summary, "", last?.Hash ?? Genesis);
                entry = entry with { Hash = HashOf(entry) };
                var prefix = "";
                if (stream.Length > 0)
                {
                    stream.Seek(-1, SeekOrigin.End);
                    if (stream.ReadByte() != '\n') prefix = "\n";
                }
                stream.Write(Encoding.UTF8.GetBytes(prefix + JsonSerializer.Serialize(ToRow(entry), Json.Line) + "\n"));
            }
        }

        private static Row? ReadLastRow(FileStream stream)
        {
            Span<byte> buffer = stackalloc byte[4096];
            var end = stream.Length;
            var foundEntry = false;
            while (end > 0)
            {
                var count = (int)Math.Min(end, buffer.Length);
                end -= count;
                stream.Position = end;
                stream.ReadExactly(buffer[..count]);
                for (var i = count - 1; i >= 0; i--)
                {
                    if (buffer[i] == '\n' && foundEntry) return ReadRowAt(end + i + 1);
                    if (buffer[i] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')) foundEntry = true;
                }
            }
            return foundEntry ? ReadRowAt(0) : null;

            Row ReadRowAt(long offset)
            {
                stream.Position = offset;
                using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                return JsonSerializer.Deserialize<Row>(reader.ReadLine()!, Json.Line)
                    ?? throw new JsonException("The audit journal's last entry is missing.");
            }
        }

        private sealed record Row(long Seq, DateTimeOffset At, string Account, string Kind, string Summary, string Hash, string Prev);

        private static Row ToRow(AuditEntry e) => new(e.Sequence, e.At, e.Account.Value, e.Kind, e.Summary, e.Hash, e.PreviousHash);

        private List<AuditEntry> ReadAll()
        {
            if (!File.Exists(_path)) return new();
            var list = new List<AuditEntry>();
            foreach (var line in File.ReadLines(_path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                Row? row;
                try { row = JsonSerializer.Deserialize<Row>(line, Json.Line); }
                catch (JsonException) { row = null; }
                list.Add(row is null
                    ? new AuditEntry(list.Count + 1, DateTimeOffset.MinValue, default, "unreadable", line, "", "")
                    : new AuditEntry(row.Seq, row.At, new AccountId(row.Account), row.Kind, row.Summary, row.Hash, row.Prev));
            }
            return list;
        }

        private static string HashOf(AuditEntry entry)
        {
            var canonical = string.Join('\u001f', entry.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture),
                entry.At.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
                entry.Account.Value ?? "", entry.Kind, entry.Summary, entry.PreviousHash);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
        }
    }

    internal static class Json
    {
        public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
        public static readonly JsonSerializerOptions Line = new(JsonSerializerDefaults.Web);

        internal static List<T> ReadList<T>(string path, JsonSerializerOptions options) where T : class
        {
            var rows = Read<List<T>>(path, options) ?? new();
            if (rows.Any(row => row is null)) throw new JsonException($"'{path}' contains an empty entry.");
            return rows;
        }

        internal static T? Read<T>(string path, JsonSerializerOptions options) where T : class
        {
            try
            {
                return JsonSerializer.Deserialize<T>(File.ReadAllText(path), options)
                    ?? throw new JsonException($"'{path}' does not contain a JSON value.");
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        public static void WriteAtomic(string path, string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, content);
                File.Move(temp, path, overwrite: true);
            }
            finally { File.Delete(temp); }
        }

        /// <summary>Exclusive lock file, so several processes do not write at the same time.</summary>
        public static FileStream Lock(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) when (DateTime.UtcNow < deadline)
                {
                    if (cancellationToken.CanBeCanceled) cancellationToken.WaitHandle.WaitOne(25);
                    else Thread.Sleep(25);
                }
            }
        }
    }
}
