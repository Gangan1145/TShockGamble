using System.Reflection;
using Terraria;
using Terraria.ID;
using Terraria.Localization;
using TerrariaApi.Server;
using TShockAPI;

namespace TShockGamble;

[ApiVersion(2, 1)]
public class Plugin : TerrariaPlugin
{
    public override string Name => "TShockGamble";
    public override string Author => "淦";
    public override string Description => "手持物品下注，支持赌大小、猜数字、老虎机（宝石版）以及玩家决斗对赌";
    public override Version Version => new(2026, 4, 4, 1); // 当前日期版本

    private static readonly Random Random = new();
    
    private static FieldInfo? _selectedItemField;
    private static PropertyInfo? _selectedItemProperty;

    private static readonly Dictionary<string, DuelChallenge> _challenges = new();

    private class DuelChallenge
    {
        public string Challenger { get; set; }
        public string Target { get; set; }
        public int ItemId { get; set; }
        public int ChallengerAmount { get; set; }
        public int AccepterAmount { get; set; }
        public DateTime ExpireTime { get; set; }
        public bool IsAccepted { get; set; }
    }

    private static readonly int[] SlotItemIds = 
    { 
        ItemID.Diamond,   // 钻石 182
        ItemID.Ruby,      // 红玉 178
        ItemID.Emerald,   // 翡翠 179
        ItemID.Sapphire,  // 蓝玉 177
        ItemID.Topaz      // 黄玉 176
    };

    private static readonly Dictionary<int, int> TripleMultipliers = new()
    {
        [ItemID.Diamond] = 20,
        [ItemID.Ruby] = 10,
        [ItemID.Emerald] = 8,
        [ItemID.Sapphire] = 5,
        [ItemID.Topaz] = 3
    };

    public Plugin(Main game) : base(game) 
    {
        var playerType = typeof(Terraria.Player);
        _selectedItemField = playerType.GetField("selectedItem", BindingFlags.Public | BindingFlags.Instance);
        
        if (_selectedItemField == null)
        {
            var prop = playerType.GetProperty("selectedItem", BindingFlags.Public | BindingFlags.Instance);
            if (prop != null && prop.PropertyType == typeof(int))
                _selectedItemProperty = prop;
            else
            {
                prop = playerType.GetProperty("SelectedItem", BindingFlags.Public | BindingFlags.Instance);
                if (prop != null && prop.PropertyType == typeof(int))
                    _selectedItemProperty = prop;
            }
        }
    }

    public override void Initialize()
    {
        Commands.ChatCommands.Add(new Command(
            "tshockgamble.use",
            GambleCommand,
            "bet", "gamble"
        ));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Commands.ChatCommands.RemoveAll(c =>
                c.CommandDelegate.Method.DeclaringType?.Assembly == Assembly.GetExecutingAssembly());
        }
        base.Dispose(disposing);
    }

    private int GetSelectedItemIndex(Terraria.Player tplayer)
    {
        if (_selectedItemField != null)
            return (int)_selectedItemField.GetValue(tplayer);
        if (_selectedItemProperty != null)
            return (int)_selectedItemProperty.GetValue(tplayer);
        return 0;
    }

    private string GetItemNameById(int itemId)
    {
        var item = TShock.Utils.GetItemById(itemId);
        if (item != null)
            return item.Name;
        return Lang.GetItemNameValue(itemId) ?? $"ID:{itemId}";
    }

    /// <summary>
    /// 手动查找在线玩家（替代 TShock.Utils.FindPlayer）
    /// </summary>
    private static List<TSPlayer> FindPlayer(string name)
    {
        var matches = new List<TSPlayer>();
        foreach (var plr in TShock.Players)
        {
            if (plr == null || !plr.Active) continue;
            if (plr.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                matches.Add(plr);
            else if (plr.Name.ToLower().Contains(name.ToLower()))
                matches.Add(plr);
        }
        return matches;
    }

    private void GambleCommand(CommandArgs args)
    {
        var player = args.Player;

        if (args.Parameters.Count == 0)
        {
            SendHelp(player);
            return;
        }

        string subCommand = args.Parameters[0].ToLower();

        if (subCommand == "size" || subCommand == "number" || subCommand == "num" || subCommand == "slot" ||
            subCommand == "duel" || subCommand == "accept" || subCommand == "cancel")
        {
            switch (subCommand)
            {
                case "size":
                    if (args.Parameters.Count != 3)
                    {
                        player.SendErrorMessage("语法错误：/bet size <数量> <大/小>");
                        return;
                    }
                    BetOnSize(player, args.Parameters[1], args.Parameters[2]);
                    break;

                case "number":
                case "num":
                    if (args.Parameters.Count != 3)
                    {
                        player.SendErrorMessage("语法错误：/bet number <数量> <1-6>");
                        return;
                    }
                    BetOnNumber(player, args.Parameters[1], args.Parameters[2]);
                    break;

                case "slot":
                    if (args.Parameters.Count != 2)
                    {
                        player.SendErrorMessage("语法错误：/bet slot <数量>");
                        return;
                    }
                    BetOnSlot(player, args.Parameters[1]);
                    break;

                case "duel":
                    if (args.Parameters.Count != 3)
                    {
                        player.SendErrorMessage("语法错误：/bet duel <玩家名> <数量>");
                        return;
                    }
                    DuelChallengeCmd(player, args.Parameters[1], args.Parameters[2]);
                    break;

                case "accept":
                    if (args.Parameters.Count > 2)
                    {
                        player.SendErrorMessage("语法错误：/bet accept [数量]");
                        return;
                    }
                    int? acceptAmount = null;
                    if (args.Parameters.Count == 2)
                    {
                        if (int.TryParse(args.Parameters[1], out int amount) && amount > 0)
                            acceptAmount = amount;
                        else
                        {
                            player.SendErrorMessage("下注数量必须是大于0的整数。");
                            return;
                        }
                    }
                    AcceptDuel(player, acceptAmount);
                    break;

                case "cancel":
                    if (args.Parameters.Count != 1)
                    {
                        player.SendErrorMessage("语法错误：/bet cancel");
                        return;
                    }
                    CancelDuel(player);
                    break;
            }
            return;
        }

        // 自然语言解析
        if (args.Parameters.Count == 2)
        {
            string param1 = args.Parameters[0];
            string param2 = args.Parameters[1];

            bool isSizeBet = IsSizeChoice(param1) || IsSizeChoice(param2);
            bool isNumberBet = IsNumberChoice(param1) || IsNumberChoice(param2);

            if (isSizeBet && !isNumberBet)
            {
                if (IsSizeChoice(param1) && int.TryParse(param2, out int amount) && amount > 0)
                    BetOnSize(player, param2, param1);
                else if (IsSizeChoice(param2) && int.TryParse(param1, out amount) && amount > 0)
                    BetOnSize(player, param1, param2);
                else
                    player.SendErrorMessage("赌大小格式错误，请使用：/bet <数量> <大/小> 或 /bet <大/小> <数量>");
            }
            else if (isNumberBet && !isSizeBet)
            {
                if (IsNumberChoice(param1) && int.TryParse(param2, out int amount) && amount > 0)
                    BetOnNumber(player, param2, param1);
                else if (IsNumberChoice(param2) && int.TryParse(param1, out amount) && amount > 0)
                    BetOnNumber(player, param1, param2);
                else
                    player.SendErrorMessage("猜数字格式错误，请使用：/bet <数量> <1-6> 或 /bet <1-6> <数量>");
            }
            else if (isSizeBet && isNumberBet)
            {
                player.SendErrorMessage("命令存在歧义，请明确使用 /bet size 或 /bet number 子命令。");
            }
            else
            {
                player.SendErrorMessage("无法识别的命令格式。输入 /bet help 查看帮助。");
            }
        }
        else
        {
            player.SendErrorMessage("命令参数数量错误。输入 /bet help 查看帮助。");
        }
    }

    private bool IsSizeChoice(string text)
    {
        string lower = text.ToLower();
        return lower == "大" || lower == "小" ||
               lower == "big" || lower == "small" ||
               lower == "d" || lower == "x";
    }

    private bool IsNumberChoice(string text)
    {
        return int.TryParse(text, out int num) && num >= 1 && num <= 6;
    }

    private void SendHelp(TSPlayer player)
    {
        player.SendInfoMessage("=== TShockGamble 赌博插件 ===");
        player.SendSuccessMessage("/bet help                         - 显示本帮助");
        player.SendSuccessMessage("【自然输入格式】");
        player.SendSuccessMessage("/bet <数量> <大/小>              - 赌大小 (1:1赔率)");
        player.SendSuccessMessage("/bet <大/小> <数量>              - 同上");
        player.SendSuccessMessage("/bet <数量> <1-6>               - 猜数字 (1:5赔率)");
        player.SendSuccessMessage("/bet <1-6> <数量>               - 同上");
        player.SendSuccessMessage("【完整子命令格式】");
        player.SendSuccessMessage("/bet size <数量> <大/小>        - 赌大小");
        player.SendSuccessMessage("/bet number <数量> <1-6>       - 猜数字");
        player.SendSuccessMessage("/bet slot <数量>                - 老虎机（宝石版）");
        player.SendSuccessMessage("/bet duel <玩家名> <数量>       - 向玩家发起决斗对赌（自己下注数量）");
        player.SendSuccessMessage("/bet accept [数量]              - 接受挑战，可指定自己的下注数量（不指定则与对方相同）");
        player.SendSuccessMessage("/bet cancel                      - 取消自己发起或收到的挑战");
        player.SendInfoMessage("别名：/gamble 同样可用");
        player.SendInfoMessage("老虎机奖励：");
        player.SendInfoMessage($"  [i:{ItemID.Diamond}][i:{ItemID.Diamond}][i:{ItemID.Diamond}] → 20倍");
        player.SendInfoMessage($"  [i:{ItemID.Ruby}][i:{ItemID.Ruby}][i:{ItemID.Ruby}] → 10倍");
        player.SendInfoMessage($"  [i:{ItemID.Emerald}][i:{ItemID.Emerald}][i:{ItemID.Emerald}] → 8倍");
        player.SendInfoMessage($"  [i:{ItemID.Sapphire}][i:{ItemID.Sapphire}][i:{ItemID.Sapphire}] → 5倍");
        player.SendInfoMessage($"  [i:{ItemID.Topaz}][i:{ItemID.Topaz}][i:{ItemID.Topaz}] → 3倍");
        player.SendInfoMessage("  任意两个相同 → 2倍");
        player.SendInfoMessage("决斗对赌规则：双方各下注相同物品种类，数量可不同；掷骰子比大小，胜者赢得双方下注总和。");
        player.SendInfoMessage("示例：手持铜币，输入 /bet duel 张三 10 → 向张三挑战，自己下注10铜币");
        player.SendInfoMessage("      对方输入 /bet accept 5 → 接受并下注5铜币（也可不输入数量，默认10）。");
    }

    #region 赌博逻辑

    private void BetOnSize(TSPlayer player, string amountStr, string choice)
    {
        var heldItem = player.TPlayer.HeldItem;
        if (heldItem == null || heldItem.IsAir)
        {
            player.SendErrorMessage("您手中没有物品，无法下注。");
            return;
        }

        if (!int.TryParse(amountStr, out int betAmount) || betAmount <= 0)
        {
            player.SendErrorMessage("下注数量必须是大于0的整数。");
            return;
        }

        if (heldItem.stack < betAmount)
        {
            player.SendErrorMessage($"您手持的 {GetItemNameById(heldItem.type)} 数量不足 {betAmount} 个。");
            return;
        }

        bool betOnBig;
        string lowerChoice = choice.ToLower();
        if (lowerChoice == "大" || lowerChoice == "big" || lowerChoice == "d")
            betOnBig = true;
        else if (lowerChoice == "小" || lowerChoice == "small" || lowerChoice == "x")
            betOnBig = false;
        else
        {
            player.SendErrorMessage("下注方向错误，请输入“大”或“小”。");
            return;
        }

        int itemId = heldItem.type;
        string itemName = GetItemNameById(itemId);

        heldItem.stack -= betAmount;
        if (heldItem.stack == 0)
            heldItem.TurnToAir();

        int slotIndex = GetSelectedItemIndex(player.TPlayer);
        player.SendData(PacketTypes.PlayerSlot, "", player.Index, slotIndex);

        int dice = Random.Next(1, 7);
        string diceStr = GetDiceFace(dice);
        player.SendInfoMessage($"🎲 骰子掷出：{diceStr} ({dice})");

        bool isBig = dice >= 4;
        bool playerWins = (betOnBig && isBig) || (!betOnBig && !isBig);

        if (playerWins)
        {
            int reward = betAmount * 2;
            player.GiveItem(itemId, reward);
            player.SendSuccessMessage($"恭喜！您猜中了大小，赢得 {reward} 个 {itemName}！");
        }
        else
        {
            player.SendErrorMessage($"很遗憾，您猜错了，损失 {betAmount} 个 {itemName}。");
        }
    }

    private void BetOnNumber(TSPlayer player, string amountStr, string numStr)
    {
        var heldItem = player.TPlayer.HeldItem;
        if (heldItem == null || heldItem.IsAir)
        {
            player.SendErrorMessage("您手中没有物品，无法下注。");
            return;
        }

        if (!int.TryParse(amountStr, out int betAmount) || betAmount <= 0)
        {
            player.SendErrorMessage("下注数量必须是大于0的整数。");
            return;
        }

        if (!int.TryParse(numStr, out int guessedNum) || guessedNum < 1 || guessedNum > 6)
        {
            player.SendErrorMessage("猜数字范围必须是1~6的整数。");
            return;
        }

        if (heldItem.stack < betAmount)
        {
            player.SendErrorMessage($"您手持的 {GetItemNameById(heldItem.type)} 数量不足 {betAmount} 个。");
            return;
        }

        int itemId = heldItem.type;
        string itemName = GetItemNameById(itemId);

        heldItem.stack -= betAmount;
        if (heldItem.stack == 0)
            heldItem.TurnToAir();

        int slotIndex = GetSelectedItemIndex(player.TPlayer);
        player.SendData(PacketTypes.PlayerSlot, "", player.Index, slotIndex);

        int dice = Random.Next(1, 7);
        string diceStr = GetDiceFace(dice);
        player.SendInfoMessage($"🎲 骰子掷出：{diceStr} ({dice})");

        bool playerWins = dice == guessedNum;

        if (playerWins)
        {
            int reward = betAmount * 6;
            player.GiveItem(itemId, reward);
            player.SendSuccessMessage($"🎉 天选之人！您猜中了点数，赢得 {reward} 个 {itemName}！");
        }
        else
        {
            player.SendErrorMessage($"很遗憾，您猜错了，损失 {betAmount} 个 {itemName}。");
        }
    }

    private void BetOnSlot(TSPlayer player, string amountStr)
    {
        var heldItem = player.TPlayer.HeldItem;
        if (heldItem == null || heldItem.IsAir)
        {
            player.SendErrorMessage("您手中没有物品，无法下注。");
            return;
        }

        if (!int.TryParse(amountStr, out int betAmount) || betAmount <= 0)
        {
            player.SendErrorMessage("下注数量必须是大于0的整数。");
            return;
        }

        if (heldItem.stack < betAmount)
        {
            player.SendErrorMessage($"您手持的 {GetItemNameById(heldItem.type)} 数量不足 {betAmount} 个。");
            return;
        }

        int itemId = heldItem.type;
        string itemName = GetItemNameById(itemId);

        heldItem.stack -= betAmount;
        if (heldItem.stack == 0)
            heldItem.TurnToAir();

        int slotIndex = GetSelectedItemIndex(player.TPlayer);
        player.SendData(PacketTypes.PlayerSlot, "", player.Index, slotIndex);

        int[] iconIndices = new int[3];
        for (int i = 0; i < 3; i++)
            iconIndices[i] = Random.Next(SlotItemIds.Length);

        string resultStr = $"[i:{SlotItemIds[iconIndices[0]]}][i:{SlotItemIds[iconIndices[1]]}][i:{SlotItemIds[iconIndices[2]]}]";
        player.SendInfoMessage($"🎰 老虎机转动：{resultStr}");

        int multiplier = GetSlotMultiplier(iconIndices);

        if (multiplier > 0)
        {
            int reward = betAmount * multiplier;
            player.GiveItem(itemId, reward);
            player.SendSuccessMessage($"🎉 恭喜！您赢得了 {multiplier} 倍奖励，获得 {reward} 个 {itemName}！");
        }
        else
        {
            player.SendErrorMessage($"很遗憾，没有中奖，损失 {betAmount} 个 {itemName}。");
        }
    }

    private int GetSlotMultiplier(int[] indices)
    {
        int id0 = SlotItemIds[indices[0]];
        int id1 = SlotItemIds[indices[1]];
        int id2 = SlotItemIds[indices[2]];

        if (id0 == id1 && id1 == id2)
            return TripleMultipliers.TryGetValue(id0, out int mul) ? mul : 0;

        if (id0 == id1 || id1 == id2 || id0 == id2)
            return 2;

        return 0;
    }

    #endregion

    #region 多人对赌（决斗）

    private void DuelChallengeCmd(TSPlayer challenger, string targetName, string amountStr)
    {
        if (!int.TryParse(amountStr, out int challengerAmount) || challengerAmount <= 0)
        {
            challenger.SendErrorMessage("下注数量必须是大于0的整数。");
            return;
        }

        var heldItem = challenger.TPlayer.HeldItem;
        if (heldItem == null || heldItem.IsAir)
        {
            challenger.SendErrorMessage("您手中没有物品，无法下注。");
            return;
        }
        int itemId = heldItem.type;
        string itemName = GetItemNameById(itemId);

        if (heldItem.stack < challengerAmount)
        {
            challenger.SendErrorMessage($"您手持的 {itemName} 数量不足 {challengerAmount} 个。");
            return;
        }

        var targetPlayers = FindPlayer(targetName);
        if (targetPlayers.Count == 0)
        {
            challenger.SendErrorMessage("未找到该玩家。");
            return;
        }
        if (targetPlayers.Count > 1)
        {
            challenger.SendErrorMessage("找到多个匹配玩家，请更精确指定。");
            return;
        }
        var targetPlayer = targetPlayers[0];
        if (targetPlayer == challenger)
        {
            challenger.SendErrorMessage("不能和自己对赌。");
            return;
        }

        string key = targetPlayer.Name.ToLower();
        if (_challenges.ContainsKey(key))
        {
            var existing = _challenges[key];
            if (!existing.IsAccepted && existing.ExpireTime > DateTime.Now)
            {
                challenger.SendErrorMessage($"玩家 {targetPlayer.Name} 当前已有其他挑战等待接受，请稍后再试。");
                return;
            }
            else
            {
                _challenges.Remove(key);
            }
        }

        var challenge = new DuelChallenge
        {
            Challenger = challenger.Name,
            Target = targetPlayer.Name,
            ItemId = itemId,
            ChallengerAmount = challengerAmount,
            AccepterAmount = 0,
            ExpireTime = DateTime.Now.AddSeconds(60),
            IsAccepted = false
        };
        _challenges[key] = challenge;

        challenger.SendSuccessMessage($"已向 {targetPlayer.Name} 发起决斗对赌！您下注 {challengerAmount} 个 {itemName}。对方需在 60 秒内输入 /bet accept [数量] 接受（数量可选）。");
        targetPlayer.SendInfoMessage($"玩家 {challenger.Name} 向您发起决斗对赌！下注物品：{itemName}，对方下注 {challengerAmount} 个。");
        targetPlayer.SendInfoMessage($"输入 /bet accept [数量] 接受挑战（数量可选，默认为 {challengerAmount}）。60秒内有效。");

        Task.Delay(60000).ContinueWith(_ =>
        {
            if (_challenges.TryGetValue(key, out var c) && c == challenge && !c.IsAccepted)
            {
                _challenges.Remove(key);
                var challengerOnline = FindPlayer(challenge.Challenger).FirstOrDefault();
                var targetOnline = FindPlayer(challenge.Target).FirstOrDefault();
                if (challengerOnline != null)
                    challengerOnline.SendErrorMessage($"您向 {challenge.Target} 发起的挑战已超时取消。");
                if (targetOnline != null)
                    targetOnline.SendErrorMessage($"来自 {challenge.Challenger} 的挑战已超时取消。");
            }
        });
    }

    private void AcceptDuel(TSPlayer accepter, int? customAmount)
    {
        string key = accepter.Name.ToLower();
        if (!_challenges.TryGetValue(key, out var challenge))
        {
            accepter.SendErrorMessage("当前没有待接受的挑战。");
            return;
        }

        if (challenge.IsAccepted)
        {
            accepter.SendErrorMessage("该挑战已被处理。");
            _challenges.Remove(key);
            return;
        }

        if (challenge.ExpireTime < DateTime.Now)
        {
            accepter.SendErrorMessage("该挑战已过期。");
            _challenges.Remove(key);
            return;
        }

        int accepterAmount = customAmount ?? challenge.ChallengerAmount;
        if (accepterAmount <= 0)
        {
            accepter.SendErrorMessage("下注数量必须大于0。");
            return;
        }

        var challengerList = FindPlayer(challenge.Challenger);
        if (challengerList.Count == 0)
        {
            accepter.SendErrorMessage("挑战者已离线，挑战取消。");
            _challenges.Remove(key);
            return;
        }
        var challenger = challengerList[0];

        var challengerItem = challenger.TPlayer.HeldItem;
        var accepterItem = accepter.TPlayer.HeldItem;

        if (challengerItem == null || challengerItem.IsAir || challengerItem.type != challenge.ItemId || challengerItem.stack < challenge.ChallengerAmount)
        {
            accepter.SendErrorMessage($"挑战者 {challenger.Name} 手持物品不足 {challenge.ChallengerAmount} 个 {GetItemNameById(challenge.ItemId)}，挑战取消。");
            _challenges.Remove(key);
            challenger.SendErrorMessage($"您发起的挑战因手持物品不足而被取消。");
            return;
        }

        if (accepterItem == null || accepterItem.IsAir || accepterItem.type != challenge.ItemId || accepterItem.stack < accepterAmount)
        {
            accepter.SendErrorMessage($"您手持的 {GetItemNameById(challenge.ItemId)} 数量不足 {accepterAmount} 个，挑战取消。");
            _challenges.Remove(key);
            challenger.SendErrorMessage($"玩家 {accepter.Name} 接受挑战时因手持物品不足，挑战取消。");
            return;
        }

        challenge.IsAccepted = true;
        challenge.AccepterAmount = accepterAmount;

        challengerItem.stack -= challenge.ChallengerAmount;
        if (challengerItem.stack == 0)
            challengerItem.TurnToAir();
        int challengerSlot = GetSelectedItemIndex(challenger.TPlayer);
        challenger.SendData(PacketTypes.PlayerSlot, "", challenger.Index, challengerSlot);

        accepterItem.stack -= accepterAmount;
        if (accepterItem.stack == 0)
            accepterItem.TurnToAir();
        int accepterSlot = GetSelectedItemIndex(accepter.TPlayer);
        accepter.SendData(PacketTypes.PlayerSlot, "", accepter.Index, accepterSlot);

        int challengerDice = Random.Next(1, 7);
        int accepterDice = Random.Next(1, 7);
        string challengerDiceStr = GetDiceFace(challengerDice);
        string accepterDiceStr = GetDiceFace(accepterDice);

        challenger.SendInfoMessage($"🎲 您掷出：{challengerDiceStr} ({challengerDice})");
        accepter.SendInfoMessage($"🎲 您掷出：{accepterDiceStr} ({accepterDice})");
        challenger.SendInfoMessage($"对手 {accepter.Name} 掷出：{accepterDiceStr} ({accepterDice})");
        accepter.SendInfoMessage($"对手 {challenger.Name} 掷出：{challengerDiceStr} ({challengerDice})");

        if (challengerDice > accepterDice)
        {
            int winnerAmount = challenge.ChallengerAmount + accepterAmount;
            challenger.GiveItem(challenge.ItemId, winnerAmount);
            challenger.SendSuccessMessage($"🎉 恭喜！您赢得了决斗，获得 {winnerAmount} 个 {GetItemNameById(challenge.ItemId)}！");
            accepter.SendErrorMessage($"很遗憾，您输掉了决斗，损失 {accepterAmount} 个 {GetItemNameById(challenge.ItemId)}。");
        }
        else if (accepterDice > challengerDice)
        {
            int winnerAmount = challenge.ChallengerAmount + accepterAmount;
            accepter.GiveItem(challenge.ItemId, winnerAmount);
            accepter.SendSuccessMessage($"🎉 恭喜！您赢得了决斗，获得 {winnerAmount} 个 {GetItemNameById(challenge.ItemId)}！");
            challenger.SendErrorMessage($"很遗憾，您输掉了决斗，损失 {challenge.ChallengerAmount} 个 {GetItemNameById(challenge.ItemId)}。");
        }
        else
        {
            challenger.GiveItem(challenge.ItemId, challenge.ChallengerAmount);
            accepter.GiveItem(challenge.ItemId, accepterAmount);
            challenger.SendInfoMessage("平局！双方下注物品已返还。");
            accepter.SendInfoMessage("平局！双方下注物品已返还。");
        }

        _challenges.Remove(key);
    }

    private void CancelDuel(TSPlayer player)
    {
        bool removed = false;
        foreach (var kv in _challenges.ToList())
        {
            if (kv.Value.Challenger.Equals(player.Name, StringComparison.OrdinalIgnoreCase))
            {
                _challenges.Remove(kv.Key);
                removed = true;
                player.SendSuccessMessage("您已取消自己发起的挑战。");
                var targetList = FindPlayer(kv.Value.Target);
                if (targetList.Count > 0)
                    targetList[0].SendErrorMessage($"玩家 {player.Name} 取消了与您的挑战。");
                break;
            }
        }

        if (!removed)
        {
            string key = player.Name.ToLower();
            if (_challenges.TryGetValue(key, out var challenge))
            {
                _challenges.Remove(key);
                player.SendSuccessMessage("您已取消收到的挑战。");
                var challengerList = FindPlayer(challenge.Challenger);
                if (challengerList.Count > 0)
                    challengerList[0].SendErrorMessage($"玩家 {player.Name} 取消了您发起的挑战。");
                removed = true;
            }
        }

        if (!removed)
            player.SendErrorMessage("当前没有可取消的挑战。");
    }

    #endregion

    private string GetDiceFace(int num) => num switch
    {
        1 => "⚀",
        2 => "⚁",
        3 => "⚂",
        4 => "⚃",
        5 => "⚄",
        6 => "⚅",
        _ => num.ToString()
    };
}