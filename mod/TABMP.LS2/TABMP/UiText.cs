using System;
using System.Text.RegularExpressions;

namespace TABMP;

/// <summary>Display only. Never change the thread culture, game settings, protocol values or seed book.</summary>
public static class UiText
{
	public static bool Chinese { get; set; } = true;

	// Only translate specific built-in labels, never player names, map aliases, saves or chat.
	public static string Map(string value) => !Chinese ? value : value switch
	{
		"The Deep Forest" => "幽深森林",
		"The Dark Moorland" => "黑暗沼泽",
		"The Peaceful Lowlands" => "宁静低地",
		"The Frozen Highlands" => "冰冻高原",
		"The Desolated Wasteland" => "荒芜废土",
		"Caustic Lands" => "腐蚀之地",
		_ => value
	};

	public static string Duration(string value)
	{
		if (!Chinese || value == null) return value;
		switch (value)
		{
		case "150 days (easy)": return "150 天（简单）";
		case "120 days (accessible)": return "120 天（普通）";
		case "100 days (challenging)": return "100 天（挑战）";
		case "80 days (brutal)": return "80 天（残酷）";
		default:
			return value.EndsWith(" days", StringComparison.Ordinal) &&
				int.TryParse(value.Substring(0, value.Length - 5), out int days) ? days + " 天" : value;
		}
	}

	public static string Population(string value) => !Chinese ? value : value switch
	{
		"Very easy" => "非常简单",
		"Easy" => "简单",
		"Accessible" => "普通",
		"Challenging" => "挑战",
		"Brutal" => "残酷",
		"Nightmare" => "噩梦",
		_ => value
	};

	public static string ColorName(string value) => !Chinese ? value : value switch
	{
		"blue" => "蓝色",
		"orange" => "橙色",
		"green" => "绿色",
		"pink" => "粉色",
		"yellow" => "黄色",
		"red" => "红色",
		"teal" => "青色",
		"purple" => "紫色",
		_ => value
	};

	public static string LobbyState(string value) => !Chinese ? value : value switch
	{
		"host" => "房主",
		"in game" => "游戏中",
		"in a level" => "已进入地图",
		"starting a game" => "正在开局",
		"in the menu" => "在主菜单",
		"connected" => "已连接",
		_ => value
	};

	public static string ConnectionError(string value) => !Chinese ? value : value switch
	{
		"no answer (is the host's game running? is its port open?)" => "房主未响应",
		"not a TABMP host (or an older TABMP)" or
		"that address isn't a TABMP host (or runs an older TABMP)" => "对方未运行 TABMP 或版本过旧",
		"a bad answer" => "收到无效回复",
		"the host's game is full" or "the game is full (8 players)" => "房间已满",
		"the host has no game password - clear the password field" => "房主未设置密码，请清空密码栏",
		"the host refused the connection (different TABMP version?)" => "房主拒绝连接，请检查 TABMP 版本",
		"the host refused the game password" => "房间密码错误",
		"the host needs a game password" => "请输入房间密码",
		"the host couldn't prove it knows the game password - not connecting" => "房间密码验证失败，已停止连接",
		_ => value
	};

	public static string UpnpStatus(string value)
	{
		if (!Chinese || string.IsNullOrEmpty(value)) return value;
		if (value.StartsWith("no UPnP router", StringComparison.Ordinal)) return "未找到支持 UPnP 的路由器，请检查设置或手动映射端口。";
		if (value.StartsWith("ports opened on the router, but", StringComparison.Ordinal)) return "端口已映射，但路由器使用内网地址，外网玩家仍无法连接。";
		return value.Replace("asking the router (UPnP)...", "正在请求路由器映射端口…")
			.Replace("UPnP failed: ", "UPnP 失败，").Replace("the router refused: ", "路由器拒绝了请求，")
			.Replace("router ports ", "路由器端口 ").Replace(" opened (UPnP)", " 已通过 UPnP 映射")
			.Replace(" opened (UPnP, through Windows)", " 已通过 Windows UPnP 映射")
			.Replace(" - internet address ", "，公网地址 ").Replace(" is already forwarded to another device", " 已映射到其他设备");
	}

	// Repair summaries arrive as log-compatible English text from either side of the connection.
	// Recognize only the known numeric templates. Leave other diagnostic details readable as sent.
	internal static string RepairSummary(string value)
	{
		if (!Chinese || string.IsNullOrEmpty(value)) return value;
		var party = Regex.Match(value, @"^([0-9]+) of ([0-9]+) clients corrected in ([0-9]+[.,][0-9]+) s$");
		if (party.Success) return $"已修复 {party.Groups[1]}/{party.Groups[2]} 台客户机，耗时 {party.Groups[3]} 秒";
		var pair = Regex.Match(value, @"^([0-9]+) units? repaired in ([0-9]+[.,][0-9]+) s$");
		return pair.Success ? $"已修复 {pair.Groups[1]} 个单位，耗时 {pair.Groups[2]} 秒" : value;
	}

	internal static string ResyncReason(string value)
	{
		if (!Chinese || string.IsNullOrEmpty(value)) return value;
		const string prefix = "the states differed from tick ";
		if (value.StartsWith(prefix, StringComparison.Ordinal) &&
			long.TryParse(value.Substring(prefix.Length).Split(';')[0], out long tick))
			return $"从第 {tick} 帧起状态不一致" + (value.Contains(";") ? "，局部修复失败" : "");
		var catchUp = Regex.Match(value, @"^background catch-up failed for slot ([0-9]+) from tick ([0-9]+): ");
		if (catchUp.Success && int.TryParse(catchUp.Groups[1].Value, out int slot) && slot < 8)
			return $"玩家 P{slot + 1} 从第 {catchUp.Groups[2]} 帧失步，单人恢复失败";
		if (value == "requested (Ctrl+Shift+R)") return "手动请求";
		if (value == "the other player disconnected") return "队友已断线";
		if (value.StartsWith("requested by ", StringComparison.Ordinal)) return value.Substring(13) + " 请求同步";
		if (value.EndsWith(" joined", StringComparison.Ordinal)) return value.Substring(0, value.Length - 7) + " 已加入";
		return value;
	}
}
