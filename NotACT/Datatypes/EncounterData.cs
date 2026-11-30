using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace Advanced_Combat_Tracker;

public class EncounterData
{
    public delegate Color ColorDataCallback(EncounterData Data);

    public delegate string ExportStringDataCallback(
        EncounterData Data, List<CombatantData> SelectiveAllies, string ExtraFormat);

    public delegate string StringDataCallback(EncounterData Data);

    public static Dictionary<string, TextExportFormatter> ExportVariables = new();

    public static Dictionary<string, ColumnDef> ColumnDefs = new();

    private bool alliesCached;

    private int changeCount;

    private DateTime alliesLastCall = DateTime.Now;

    private bool alliesManual;

    private List<CombatantData> cachedAllies;

    private string cachedEncId;

    private bool encIdCached;

    private List<DateTime> endTimes = new();

    private readonly bool ignoreEnemies;

    private readonly HashSet<int> includedTimeSorters = new();

    private readonly bool sParsing;

    private List<DateTime> startTimes = new();

    // 上次收尾（Trim＋Title）時 EndTimes 的筆數：同一段結束只收尾一次。
    private int finalizedEndCount;

    private bool redundantEndLogged;

    private string title = ActGlobals.Trans["encounterData-defaultEncounterName"];

    private string zoneName;

    public EncounterData(string CharName, string ZoneName, bool IgnoreEnemies, ZoneData Parent)
    {
        sParsing = true;
        ignoreEnemies = IgnoreEnemies;
        this.CharName = CharName;
        zoneName = ZoneName;
        this.Parent = Parent;
    }

    public EncounterData(string CharName, string ZoneName, ZoneData Parent)
    {
        sParsing = false;
        ignoreEnemies = false;
        this.CharName = CharName;
        zoneName = ZoneName;
        this.Parent = Parent;
    }

    public HistoryRecord HistoryRecord { get; set; }

    public bool DuplicateDetection { get; set; }

    public static string[] ColTypeCollection
    {
        get
        {
            var colTypeCollection = new string[ColumnDefs.Count];
            var i = 0;
            foreach (var columnDef in ColumnDefs)
            {
                colTypeCollection[i] = columnDef.Value.SqlDataType;
                i++;
            }

            return colTypeCollection;
        }
    }

    public static string[] ColHeaderCollection
    {
        get
        {
            var colHeaderCollection = new string[ColumnDefs.Count];
            var i = 0;
            foreach (var columnDef in ColumnDefs)
            {
                colHeaderCollection[i] = columnDef.Value.SqlDataName;
                i++;
            }

            return colHeaderCollection;
        }
    }

    public static string ColHeaderString => string.Join(",", ColHeaderCollection);

    public string[] ColCollection
    {
        get
        {
            var colCollection = new string[ColumnDefs.Count];
            var i = 0;
            foreach (var columnDef in ColumnDefs)
            {
                colCollection[i] = columnDef.Value.GetSqlData(this);
                i++;
            }

            return colCollection;
        }
    }

    public ZoneData Parent { get; set; }

    // 遭遇內容（招式、隊友、時間、標題、名字、進行中與否）每變一次就加一，一律在變更做完之後才加：
    // 先讀它再讀內容的人，讀到一半被改也一定會在下一次讀到不同的值。不涵蓋直接改 Items／StartTimes 這些清單的內容。
    public int ChangeCount => Volatile.Read(ref changeCount);

    private void MarkChanged() => Interlocked.Increment(ref changeCount);

    private string charName;

    public string CharName
    {
        get => charName;
        set
        {
            charName = value;
            MarkChanged();
        }
    }

    public string ZoneName
    {
        get
        {
            if (zoneName == ActGlobals.Trans["mergedEncounterTerm-all"] && Parent != null) return Parent.ZoneName;

            return zoneName;
        }
        set
        {
            zoneName = value;
            MarkChanged();
        }
    }

    private bool active;

    public bool Active
    {
        get => active;
        set
        {
            active = value;
            MarkChanged();
        }
    }

    public List<DateTime> StartTimes
    {
        get
        {
            for (var i = startTimes.IndexOf(DateTime.MaxValue);
                 i >= 0;
                 i = startTimes.IndexOf(DateTime.MaxValue))
                startTimes.RemoveAt(i);

            return startTimes;
        }
        set
        {
            startTimes = value;
            MarkChanged();
        }
    }

    public List<DateTime> EndTimes
    {
        get
        {
            for (var i = endTimes.IndexOf(DateTime.MinValue); i >= 0; i = endTimes.IndexOf(DateTime.MinValue))
                endTimes.RemoveAt(i);

            return endTimes;
        }
        set
        {
            endTimes = value;
            MarkChanged();
        }
    }

    public string Title
    {
        get => zoneName == ActGlobals.Trans["mergedEncounterTerm-all"]
                   ? ActGlobals.Trans["mergedEncounterTerm-all"]
                   : title;
        set
        {
            title = value;
            MarkChanged();
        }
    }

    public DateTime StartTime
    {
        get
        {
            var dateTime = DateTime.MaxValue;
            for (var i = 0; i < Items.Count; i++)
            {
                var combatantData = Items.Values[i];
                if (combatantData.StartTime < dateTime) dateTime = combatantData.StartTime;
            }

            return dateTime;
        }
    }

    public DateTime EndTime
    {
        get
        {
            if (ActGlobals.longDuration)
            {
                var dateTime = DateTime.MinValue;
                for (var i = 0; i < Items.Count; i++)
                {
                    var combatantData = Items.Values[i];
                    if (combatantData.EndTime > dateTime) dateTime = combatantData.EndTime;
                }

                return dateTime;
            }

            return ShortEndTime;
        }
    }

    public DateTime ShortEndTime
    {
        get
        {
            var dateTime = DateTime.MinValue;
            var allies = !ignoreEnemies ? GetAllies() : new List<CombatantData>(Items.Values);
            if (allies.Count == 0) allies = new List<CombatantData>(Items.Values);

            foreach (var combatantData in allies)
                if (combatantData.ShortEndTime > dateTime)
                    dateTime = combatantData.ShortEndTime;

            return dateTime;
        }
    }

    public TimeSpan Duration
    {
        get
        {
            if (StartTimes.Count > 1)
            {
                try
                {
                    var duration = default(TimeSpan);
                    for (var i = 0; i < StartTimes.Count; i++)
                        if (EndTimes.Count == i)
                            duration += EndTime - StartTimes[i];
                        else
                            duration += EndTimes[i] - StartTimes[i];

                    return duration;
                }
                catch
                {
                    return TimeSpan.Zero;
                }
            }

            if (EndTime > StartTime) return EndTime - StartTime;

            return TimeSpan.Zero;
        }
    }

    public string DurationS => Duration.Hours == 0
                                   ? $"{Duration.Minutes:00}:{Duration.Seconds:00}"
                                   : $"{Duration.Hours:00}:{Duration.Minutes:00}:{Duration.Seconds:00}";

    // Damage／Healed 與 LINQ Sum 相同（照清單順序 checked 累加），只是不配置列舉器。
    public long Damage
    {
        get
        {
            var sum = 0L;
            foreach (var t in !ignoreEnemies ? GetAllies() : new List<CombatantData>(Items.Values))
                sum = checked(sum + t.Damage);
            return sum;
        }
    }

    public int AlliedKills =>
        (!ignoreEnemies ? GetAllies() : new List<CombatantData>(Items.Values)).Sum(
            combatantData => combatantData.Kills);

    public int AlliedDeaths => (!ignoreEnemies ? GetAllies() : new List<CombatantData>(Items.Values))
                               .Where(combatantData => !combatantData.Name.Contains(" "))
                               .Sum(combatantData => combatantData.Deaths);

    public long Healed
    {
        get
        {
            var sum = 0L;
            foreach (var combatantData in !ignoreEnemies ? GetAllies() : new List<CombatantData>(Items.Values))
                sum = checked(sum + combatantData.Healed);
            return sum;
        }
    }

    public double DPS => Damage / Duration.TotalSeconds;

    public string EncId
    {
        get
        {
            if (encIdCached) return cachedEncId;

            try
            {
                cachedEncId = GetHashCode().ToString("x8");
            }
            catch (InvalidOperationException)
            {
                return cachedEncId ?? "";
            }

            encIdCached = true;
            return cachedEncId;
        }
    }

    public int NumCombatants => Items.Count;

    public int NumAllies => GetAllies().Count;

    public int NumEnemies => NumCombatants - NumAllies;

    public SortedList<string, CombatantData> Items { get; set; } = new();

    public List<LogLineEntry> LogLines { get; set; } = new();

    public Dictionary<string, object> Tags { get; set; } = new();

    public string GetColumnByName(string name) => 
        ColumnDefs.TryGetValue(name, out var value) ? value.GetCellData(this) : string.Empty;

    public void Trim()
    {
        Items.TrimExcess();
        for (var i = 0; i < Items.Count; i++) 
            Items.Values[i].Trim();
    }

    public void AddCombatAction(MasterSwing action)
    {
        try
        {
            AddCombatActionCore(action);
        }
        finally
        {
            MarkChanged();
        }
    }

    private void AddCombatActionCore(MasterSwing action)
    {
        // Check if we need to avoid duplicate actions
        if (DuplicateDetection && includedTimeSorters.Contains(action.TimeSorter))
        {
            // If this action is already included, do nothing
            return;
        }

        // Add the action's time sorter to the included time sorters collection
        if (DuplicateDetection) 
            includedTimeSorters.Add(action.TimeSorter);

        // Set the parent encounter of the action to the current instance
        action.ParentEncounter = this;

        // Invalidate any cached values
        InvalidateCachedValues();

        // Get the attacker and victim names in uppercase
        var attackerName = action.Attacker.ToUpper();
        var victimName = action.Victim.ToUpper();

        // Check if we should skip parsing based on selective lists and ignoreEnemies setting
        var shouldSkipParsing =
            !sParsing ||
            ActGlobals.oFormActMain.SelectiveListGetSelected(attackerName) ||
            (ActGlobals.oFormActMain.SelectiveListGetSelected(victimName) && !ignoreEnemies);

        // Add the action to the appropriate combatant's collection
        if (shouldSkipParsing)
        {
            if (!Items.TryGetValue(attackerName, out var combatant))
            {
                // If this is a new combatant, create a new CombatantData object and add it to the dictionary
                combatant = new CombatantData(action.Attacker, this);
                Items.Add(attackerName, combatant);
            }

            // Add the action to the combatant's collection
            combatant.AddCombatAction(action);
        }

        // Add the reverse combat action if parsing is not skipped
        if (shouldSkipParsing)
        {
            AddReverseCombatAction(action);
        }
    }


    public void InvalidateCachedValues()
    {
        encIdCached = false;
    }

    public void InvalidateCachedValues(bool Recursive)
    {
        InvalidateCachedValues();
        if (!Recursive) return;
        for (var i = 0; i < Items.Count; i++) 
            Items.Values[i].InvalidateCachedValues(true);
    }

    private void AddReverseCombatAction(MasterSwing action)
    {
        // Get the victim name in uppercase
        var victimName = action.Victim.ToUpper();

        // Look up the victim combatant in the dictionary
        if (!Items.TryGetValue(victimName, out var victimCombatant))
        {
            // If the victim combatant is not found, create a new CombatantData object and add it to the dictionary
            victimCombatant = new CombatantData(action.Victim, this);
            Items.Add(victimName, victimCombatant);
        }

        // Add the reverse combat action to the victim combatant
        victimCombatant.AddReverseCombatAction(action);
    }


    // 可重複呼叫：每個開始時間最多對應一個結束時間；已對應完就不再加，收尾在同一段結束只做一次。
    public void EndCombat(bool Finalize)
    {
        var logRedundant = false;
        int startCount = 0, endCount = 0;
        lock (ActGlobals.ActionDataLock)
        {
            try
            {
                Active = false;
                var starts = StartTimes;
                var ends = EndTimes;
                if (ends.Count < starts.Count)
                {
                    var start = starts[ends.Count];
                    var end = EndTime;
                    ends.Add(start < end ? end : start);
                }
                else if (!redundantEndLogged)
                {
                    redundantEndLogged = logRedundant = true;
                    startCount = starts.Count;
                    endCount = ends.Count;
                }

                if (Finalize && finalizedEndCount != ends.Count)
                {
                    Trim();
                    Title = GetStrongestEnemy(ActGlobals.charName)!;
                    finalizedEndCount = ends.Count;
                }
            }
            finally
            {
                MarkChanged();
            }
        }

        // 每場最多一行：回答「修好後重複結束還會不會發生、從哪條執行緒來」。
        if (logRedundant)
            ActGlobals.oFormActMain?.PluginLog?.Debug(
                "[NotAct] 戰鬥已結束又被要求結束一次，略過（開始 {Starts} 筆、結束 {Ends} 筆、收尾 {Finalize}、合併紀錄 {Merged}、執行緒 {Thread}）",
                startCount, endCount, Finalize, zoneName == ActGlobals.Trans["mergedEncounterTerm-all"],
                Thread.CurrentThread.Name ?? Environment.CurrentManagedThreadId.ToString());
    }

    public void SetAlliesUncached()
    {
        if (!alliesManual) alliesCached = false;
        MarkChanged();
    }

    public void SetAllies(List<CombatantData> allies)
    {
        if (allies == null || allies.Count == 0)
        {
            alliesCached = false;
            alliesManual = false;
        }
        else
        {
            cachedAllies = allies;
            alliesCached = true;
            alliesManual = true;
        }

        MarkChanged();
    }

    public List<CombatantData> GetAllies() => GetAllies(false);

    public List<CombatantData> GetAllies(bool allowLimited)
    {
        if (alliesCached || (allowLimited && DateTime.Now.Second == alliesLastCall.Second) ||
            (cachedAllies != null && Active && Title == ActGlobals.Trans["mergedEncounterTerm-all"]))
        {
            return cachedAllies;
        }

        if (GetIgnoreEnemies())
        {
            return new List<CombatantData>(Items.Values);
        }

        var combatant = GetCombatant(CharName);
        if (combatant == null)
        {
            return new List<CombatantData>();
        }

        var sortedAllies = new SortedList<string, AllyObject>
        {
            { combatant.Name.ToUpper(), new AllyObject(combatant) }
        };

        var listChanged = true;
        while (listChanged)
        {
            listChanged = false;

            for (var i = 0; i < sortedAllies.Count; i++)
            {
                ImmutableArray<KeyValuePair<string,int>> subAllies;
                try
                {
                    subAllies = sortedAllies.Values[i].cd.SnapshotAllies();
                }
                catch (InvalidOperationException)
                {
                    continue;
                }
                foreach (var (name, value) in subAllies)
                {
                    if (!sortedAllies.ContainsKey(name))
                    {
                        var combatant2 = GetCombatant(name);
                        if (combatant2 == null)
                            continue;

                        sortedAllies.Add(name, new AllyObject(combatant2));
                        listChanged = true;
                    }

                    sortedAllies[name].allyVal += sortedAllies.Values[i].allyVal > 0 ? value : -value;
                }
            }
        }

        var list = new List<CombatantData>();
        var thisCombatantIsEnemy = sortedAllies[combatant.Name.ToUpper()].allyVal < 0;

        foreach (var ally in sortedAllies)
        {
            if (thisCombatantIsEnemy)
            {
                if (ally.Value.allyVal < 0)
                {
                    list.Add(ally.Value.cd);
                }
            }
            else if (ally.Value.allyVal > 0)
            {
                list.Add(ally.Value.cd);
            }
        }

        list.RemoveAll(item => item == null);

        cachedAllies = list;
        alliesCached = true;
        alliesLastCall = DateTime.Now;

        return cachedAllies;
    }


    public CombatantData? GetCombatant(string? Name) => 
        Name == null ? null : Items.TryGetValue(Name.ToUpper(), out var value) ? value : null;

    public int GetEncounterSuccessLevel()
    {
        if (sParsing && ignoreEnemies)
            return 0;

        var allies = GetAllies();
        if (allies.Count == 0)
            return 0;

        var strongestEnemy = GetStrongestEnemy(CharName);
        var strongestEnemyCombatant = GetCombatant(strongestEnemy);
        if (strongestEnemyCombatant == null)
            return 0;

        var isEnemyDefeated = strongestEnemyCombatant.Deaths > 0;
        var areAlliesAlive = allies.Any(combatantData =>
                                            combatantData.Deaths == 0 && combatantData.Name != "Unknown" &&
                                            !combatantData.Name.Contains(" "));

        if (isEnemyDefeated && areAlliesAlive)
            return 1;
        if (isEnemyDefeated || areAlliesAlive)
            return 2;

        return 3;
    }


    public string? GetStrongestEnemy(string combatantName)
    {
        if (sParsing && ignoreEnemies)
        {
            return ActGlobals.Trans["encounterData-defaultEncounterName"];
        }

        var allies = GetAllies();
        if (allies.Count == 0)
        {
            return ActGlobals.Trans["encounterData-defaultEncounterName"];
        }

        var enemies = Items.Values
                           .Where(c => !allies.Contains(c))
                           .Select(c => new
                           {
                               Name = c.Name,
                               DamagePerDeath = c.Deaths > 0 ? c.DamageTaken / c.Deaths : c.DamageTaken
                           })
                           .OrderByDescending(c => c.DamagePerDeath)
                           .ToList();

        return enemies.Count == 0 ? null : enemies[0].Name;
    }


    public string GetMaxHit(bool ShowType = true, bool UseSuffix = true)
    {
        var allies = ignoreEnemies ? new List<CombatantData>(Items.Values) : GetAllies();
        var all = ActGlobals.Trans["attackTypeTerm-all"];

        var max = new MaxByDamage();
        foreach (var combatant in allies)
        {
            if (combatant.GetAttackType(all, CombatantData.DamageTypeDataOutgoingDamage)?.Items is not { } items)
                continue;
            foreach (var swing in items)
                if (swing.Damage > 0)
                    max.Offer(swing);
        }

        var maxSwing = max.Result;
        if (maxSwing == null)
            return string.Empty;

        var arg = FirstOwnerName(allies, all, CombatantData.DamageTypeDataOutgoingDamage, maxSwing);

        if (arg == null)
            return string.Empty;

        var damageString = ActGlobals.oFormActMain.CreateDamageString(maxSwing.Damage, UseSuffix, !ShowType);
        return ShowType
                   ? $"{arg}-{maxSwing.AttackType}-{damageString}"
                   : $"{arg}-{damageString}";
    }


    public string GetMaxHeal(bool ShowType = true, bool CountWards = true, bool UseSuffix = true)
    {
        var allies = !ignoreEnemies ? GetAllies() : new List<CombatantData>(Items.Values);
        var all = ActGlobals.Trans["attackTypeTerm-all"];
        var ward = CountWards ? null : ActGlobals.Trans["specialAttackTerm-wardAbsorb"];

        var max = new MaxByDamage();
        foreach (var a in allies)
        {
            var attackType = a.GetAttackType(all, CombatantData.DamageTypeDataOutgoingHealing);
            if (attackType == null)
                continue;
            foreach (var s in attackType.Items)
                if (CountWards || s.DamageType != ward)
                    max.Offer(s);
        }

        var maxHealSwing = max.Result;
        if (maxHealSwing == null)
            return string.Empty;

        var combatantName =
            FirstOwnerName(allies, all, CombatantData.DamageTypeDataOutgoingHealing, maxHealSwing) ?? string.Empty;
        var damageString = ActGlobals.oFormActMain.CreateDamageString(maxHealSwing.Damage, UseSuffix, ShowType);

        return ShowType
                   ? $"{combatantName}-{maxHealSwing.AttackType}-{damageString}"
                   : $"{combatantName}-{damageString}";
    }

    // 與 MaxBy(s => s.Damage) 逐筆餵入的結果相同：鍵為 null 的跳過（全是 null 回第一筆）、比較器同
    // Comparer<Dnum>.Default、相等時保留先到的。
    private struct MaxByDamage
    {
        private MasterSwing? first, best;
        private Dnum? bestKey;

        public void Offer(MasterSwing swing)
        {
            var key = swing.Damage;
            first ??= swing;
            if (key is null) return;
            if (bestKey is null || Comparer<Dnum>.Default.Compare(key, bestKey) > 0)
            {
                best = swing;
                bestKey = key;
            }
        }

        public readonly MasterSwing? Result => bestKey is null ? first : best;
    }

    // 與 allies.FirstOrDefault(a => a.GetAttackType(all, type) is { } t && ContainsSwing(t.Items, target))?.Name 相同。
    private static string? FirstOwnerName(List<CombatantData> allies, string all, string type, MasterSwing target)
    {
        foreach (var a in allies)
            if (a.GetAttackType(all, type) is { } attackType && ContainsSwing(attackType.Items, target))
                return a.Name;
        return null;
    }

    // 與 items.Contains(target) 結果相同（MasterSwing.Equals＝兩邊 ToString 相等，每比一下配置兩個字串）。ToString 以
    // Time:s 開頭，不同秒的兩下必不相等，所以只有同一秒的才真的呼叫 Equals；子類別可能改寫 Equals／ToString，照原樣呼叫。
    private static bool ContainsSwing(List<MasterSwing> items, MasterSwing target)
    {
        var span = CollectionsMarshal.AsSpan(items ?? throw new NullReferenceException());
        var exact = target.GetType() == typeof(MasterSwing);
        var second = target.Time.Ticks / TimeSpan.TicksPerSecond;
        var targetPlain = exact && !HasBar(target);
        foreach (var swing in span)
        {
            if (swing is null) continue;
            if (exact && swing.GetType() == typeof(MasterSwing))
            {
                if (ReferenceEquals(swing, target)) return true;
                if (swing.Time.Ticks / TimeSpan.TicksPerSecond != second) continue;
                if (targetPlain && !HasBar(swing) && !SameTextFields(swing, target)) continue;
            }

            if (swing.Equals(target)) return true;
        }

        return false;
    }

    // ToString＝Time|Damage|Attacker|Special|AttackType|DamageType|Victim。後五欄都不含 '|' 時，從右邊切出的五段
    // 就是這五欄本身，所以任一欄不同＝ToString 不同，不必組字串；含 '|' 的照舊交給 Equals。null 與空字串印出來一樣。
    private static bool HasBar(MasterSwing s) =>
        Bar(s.Attacker) || Bar(s.Special) || Bar(s.AttackType) || Bar(s.DamageType) || Bar(s.Victim);

    private static bool Bar(string? field) => field != null && field.Contains('|');

    private static bool SameTextFields(MasterSwing a, MasterSwing b) =>
        Same(a.Attacker, b.Attacker) && Same(a.Victim, b.Victim) && Same(a.AttackType, b.AttackType) &&
        Same(a.Special, b.Special) && Same(a.DamageType, b.DamageType);

    private static bool Same(string? a, string? b) => string.Equals(a ?? string.Empty, b ?? string.Empty);
    
    public bool GetIsSelective() => sParsing;

    public bool GetIgnoreEnemies() => ignoreEnemies;

    public override string ToString()
    {
        if (StartTime == DateTime.MaxValue) return $"{Title} - [{DurationS}]";

        return (DateTime.Now - StartTime).TotalHours > 12.0
                   ? string.Format("{0} - [{1}] ({3}) {2}", Title, DurationS, StartTime.ToLongTimeString(),
                                   StartTime.ToShortDateString())
                   : $"{Title} - [{DurationS}] {StartTime.ToLongTimeString()}";
    }

    public override bool Equals(object? obj)
    {
        if (obj == null || GetType() != obj.GetType())
            return false;

        var encounterData = (EncounterData)obj;
        return ToString().Equals(encounterData.ToString());
    }


    public override int GetHashCode()
    {
        var items = new List<CombatantData>(Items.Values);
        var num = items.Aggregate(0L, (current, combatantData) => current + combatantData.GetHashCode());
        return num.GetHashCode();
    }

    public class TextExportFormatter
    {
        public ExportStringDataCallback GetExportString;

        public TextExportFormatter(
            string Name, string Label, string Description, ExportStringDataCallback FormatterCallback)
        {
            this.Name = Name;
            this.Label = Label;
            this.Description = Description;
            GetExportString = FormatterCallback;
        }

        public string Label { get; }

        public string Description { get; }

        public string Name { get; }
    }

    public class ColumnDef
    {
        public ColorDataCallback GetCellBackColor = Data => Color.Transparent;
        public StringDataCallback GetCellData;

        public ColorDataCallback GetCellForeColor = Data => Color.Transparent;

        public StringDataCallback GetSqlData;

        public ColumnDef(
            string Label, bool DefaultVisible, string SqlDataType, string SqlDataName,
            StringDataCallback CellDataCallback, StringDataCallback SqlDataCallback)
        {
            this.Label = Label;
            this.DefaultVisible = DefaultVisible;
            this.SqlDataType = SqlDataType;
            this.SqlDataName = SqlDataName;
            GetCellData = CellDataCallback;
            GetSqlData = SqlDataCallback;
        }

        public string SqlDataType { get; }

        public string SqlDataName { get; }

        public bool DefaultVisible { get; }

        public string Label { get; }
    }

    private class AllyObject
    {
        public int allyVal;
        public readonly CombatantData cd;

        public AllyObject(CombatantData combatant)
        {
            cd = combatant;
            allyVal = 0;
        }

        public override string ToString()
        {
            return allyVal.ToString();
        }
    }
}
