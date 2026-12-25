using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;

namespace TABMP.Launcher;

/// <summary>
/// The Windows firewall: checks whether incoming connections to the game reach it (a host must accept the other
/// players' connections) and adds or removes the launcher's own rule. Reading uses the firewall's COM API
/// (HNetCfg.FwPolicy2) late-bound; changes go through netsh, run elevated.
/// </summary>
internal static class Firewall
{
	/// <summary>The name of the rule the launcher creates.</summary>
	public const string RuleName = ModInfo.ProductName;

	/// <summary>Names the rule had in earlier versions (still recognised and removed).</summary>
	private static readonly string[] OldNames = new string[2] { "They Are Billions Multiplayer", "TABMP LS2 co-op" };

	/// <summary>True if the launcher's rule (under its current or an old name) exists.</summary>
	public static bool OurRuleExists()
	{
		try
		{
			Type typeFromProgID = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
			if (typeFromProgID == null)
			{
				return false;
			}
			foreach (object item in (IEnumerable)Get(Activator.CreateInstance(typeFromProgID), "Rules"))
			{
				try
				{
					string text = Get(item, "Name") as string;
					if (text == RuleName || OldNames.Contains(text))
					{
						return true;
					}
				}
				catch
				{
				}
			}
		}
		catch
		{
		}
		return false;
	}

	/// <summary>Reads a property of a late-bound COM object.</summary>
	private static object Get(object o, string p, params object[] a)
	{
		return o.GetType().InvokeMember(p, BindingFlags.GetProperty, null, o, a);
	}

	/// <summary>Whether incoming TCP connections to <paramref name="exe"/> on <paramref name="port"/> are allowed (see the overload).</summary>
	public static bool? Check(int port, string exe, out string why)
	{
		List<string> rules;
		return Check(port, exe, out why, out rules);
	}

	/// <summary>
	/// Whether incoming TCP connections to <paramref name="exe"/> on <paramref name="port"/> are allowed on the
	/// current network profile: true if the firewall is off or an enabled allow rule matches (program and port); false
	/// if a block rule matches (block wins, as in the firewall) or no rule allows it; null if the firewall can't be
	/// queried. <paramref name="why"/> explains; <paramref name="rules"/> names the allow rules.
	/// </summary>
	public static bool? Check(int port, string exe, out string why, out List<string> rules)
	{
		why = "";
		rules = new List<string>();
		try
		{
			Type typeFromProgID = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
			if (typeFromProgID == null)
			{
				why = UiText.Chinese ? "无法查询防火墙" : "the firewall can't be queried";
				return null;
			}
			object o = Activator.CreateInstance(typeFromProgID);
			int num = Convert.ToInt32(Get(o, "CurrentProfileTypes"));
			bool flag = false;
			int[] array = new int[3] { 1, 2, 4 };
			foreach (int num2 in array)
			{
				if ((num & num2) != 0 && Convert.ToBoolean(Get(o, "FirewallEnabled", num2)))
				{
					flag = true;
				}
			}
			if (!flag)
			{
				why = UiText.Chinese ? "当前网络的 Windows 防火墙已关闭" : "the Windows firewall is off on this network";
				return true;
			}
			bool flag2 = false;
			bool flag3 = false;
			List<string> list = rules;
			foreach (object item2 in (IEnumerable)Get(o, "Rules"))
			{
				try
				{
					// Direction 1 = inbound; Protocol 6 = TCP, 256 = any; Action 1 = allow (0 = block). A rule with no program applies to every program.
					if (Convert.ToInt32(Get(item2, "Direction")) != 1 || !Convert.ToBoolean(Get(item2, "Enabled")) || (Convert.ToInt32(Get(item2, "Profiles")) & num) == 0)
					{
						continue;
					}
					int num3 = Convert.ToInt32(Get(item2, "Protocol"));
					if (num3 != 6 && num3 != 256)
					{
						continue;
					}
					string text = Get(item2, "ApplicationName") as string;
					if ((!string.IsNullOrEmpty(text) && !string.Equals(Path.GetFullPath(text), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase)) || !PortIn(Get(item2, "LocalPorts") as string, port))
					{
						continue;
					}
					if (Convert.ToInt32(Get(item2, "Action")) == 1)
					{
						flag2 = true;
						string item = Get(item2, "Name") as string;
						if (!list.Contains(item))
						{
							list.Add(item);
						}
					}
					else
					{
						flag3 = true;
					}
				}
				catch
				{
				}
			}
			if (flag3)
			{
				why = UiText.Chinese ? "防火墙规则阻止了此程序或端口，请检查之前是否拒绝了防火墙提示" : "a firewall rule BLOCKS this program or port (perhaps \"cancel\" was clicked at a firewall prompt)";
				return false;
			}
			if (flag2)
			{
				why = (UiText.Chinese ? "允许此连接的规则 " : list.Count == 1 ? "allowed by the rule " : "allowed by the rules ")
					+ string.Join(", ", list.Select(n => "\"" + n + "\""));
				return true;
			}
			why = UiText.Chinese ? "尚无允许此连接的规则" : "no firewall rule allows it yet";
			return false;
		}
		catch (Exception ex)
		{
			why = (UiText.Chinese ? "无法查询防火墙 (" : "the firewall can't be queried (") + ex.Message + ")";
			return null;
		}
	}

	/// <summary>True if a rule's port list ("*", "8000", "8000-8100", comma-separated) includes the port.</summary>
	private static bool PortIn(string spec, int port)
	{
		if (string.IsNullOrEmpty(spec) || spec == "*")
		{
			return true;
		}
		string[] array = spec.Split(',');
		for (int i = 0; i < array.Length; i++)
		{
			string text = array[i].Trim();
			int num = text.IndexOf('-');
			int result3;
			if (num > 0)
			{
				if (int.TryParse(text.Substring(0, num), out var result) && int.TryParse(text.Substring(num + 1), out var result2) && port >= result && port <= result2)
				{
					return true;
				}
			}
			else if (int.TryParse(text, out result3) && result3 == port)
			{
				return true;
			}
		}
		return false;
	}

	/// <summary>Runs a command line elevated (UAC prompt) and hidden; true if it succeeded within 20 s.</summary>
	public static bool Run(string netshArgs)
	{
		try
		{
			using Process process = Process.Start(new ProcessStartInfo("cmd.exe", "/c " + netshArgs)
			{
				Verb = "runas",
				UseShellExecute = true,
				WindowStyle = ProcessWindowStyle.Hidden
			});
			process.WaitForExit(20000);
			return process.ExitCode == 0;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>Replaces the launcher's rule with one allowing incoming TCP on <paramref name="port"/> on every profile.</summary>
	public static bool Create(int port)
	{
		return Run(string.Format("netsh advfirewall firewall delete rule name=\"{0}\" >nul & netsh advfirewall firewall add rule name=\"{1}\" dir=in action=allow protocol=TCP localport={2} profile=any", RuleName, RuleName, port));
	}

	/// <summary>Removes the launcher's rule (and rules under its old names).</summary>
	public static bool Remove()
	{
		return Run(string.Join(" & ", from n in new string[1] { RuleName }.Concat(OldNames)
			select "netsh advfirewall firewall delete rule name=\"" + n + "\""));
	}
}
