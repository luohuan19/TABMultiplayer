using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace TABMP.Launcher;

/// <summary>
/// Updates from the project's GitHub releases: finds the latest release, downloads its .zip, checks its SHA-256 and
/// installs it over the mod folder, keeping the player's settings, map list and runs.
/// </summary>
internal static class Updater
{
	/// <summary>A GitHub release: tag, name, page, notes, its .zip (URL, name, size, SHA-256 if published) and version.</summary>
	public sealed class Release
	{
		public string Tag;

		public string Name;

		public string Page;

		public string Notes;

		public string ZipUrl;

		public string ZipName;

		public string Sha256;

		public long ZipSize;

		public Version Version;

		public string DisplayVersion => Version.ToString(3) + "-stability." + Version.Revision;
	}

	/// <summary>The GitHub repository (owner/name) the releases come from.</summary>
	public const string Repo = "luohuan19/TABMultiplayer";

	/// <summary>The first version number (2 to 4 parts) in a string such as "v0.13.8" or "TABMP 0.13.8", or null.</summary>
	public static Version Parse(string v)
	{
		v = v?.Replace("-stability.", ".");
		Match j = Regex.Match(v ?? "", "(\\d+)\\.(\\d+)(?:\\.(\\d+))?(?:\\.(\\d+))?");
		if (!j.Success)
		{
			return null;
		}
		return new Version(G(1), G(2), G(3), G(4));
		int G(int i)
		{
			if (!j.Groups[i].Success)
			{
				return 0;
			}
			return int.Parse(j.Groups[i].Value);
		}
	}

	/// <summary>A web client for the GitHub API (TLS 1.2 on, which .NET 4.8 doesn't always enable by default).</summary>
	private static WebClient Client()
	{
		try
		{
			ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
		}
		catch
		{
		}
		return new WebClient
		{
			Headers = 
			{
				[HttpRequestHeader.UserAgent] = ("TABMP-launcher/" + TABMP.ModInfo.Version),
				[HttpRequestHeader.Accept] = "application/vnd.github+json"
			}
		};
	}

	/// <summary>
	/// The latest release, or null with the reason. The .zip's SHA-256 comes from the asset's digest, or else from a
	/// line of the release notes that mentions sha256 (and the zip's name, if the notes name any zip).
	/// </summary>
	public static Release Latest(out string why)
	{
		why = null;
		if (ModInfo.Edition.StartsWith("catchup.", StringComparison.Ordinal))
		{
			why = UiText.Chinese ? "实验版已停用自动更新" : "updates disabled for experimental builds";
			return null;
		}
		try
		{
			string input;
			using (WebClient webClient = Client())
			{
				input = webClient.DownloadString("https://api.github.com/repos/" + Repo + "/releases/latest");
			}
			Dictionary<string, object> dictionary = new JavaScriptSerializer
			{
				MaxJsonLength = 8388608
			}.Deserialize<Dictionary<string, object>>(input);
			Release release = new Release
			{
				Tag = S(dictionary, "tag_name"),
				Name = S(dictionary, "name"),
				Page = S(dictionary, "html_url"),
				Notes = (S(dictionary, "body") ?? "")
			};
			release.Version = Parse(release.Tag) ?? Parse(release.Name);
			if (dictionary.TryGetValue("assets", out var value) && value is ArrayList arrayList)
			{
				foreach (Dictionary<string, object> item in arrayList)
				{
					string text = S(item, "name") ?? "";
					// The same release may also carry the relay kit and a source archive.
					if (Regex.IsMatch(text, @"^TABMP-\d+\.\d+\.\d+-stability\.\d+\.zip$", RegexOptions.IgnoreCase))
					{
						release.ZipName = text;
						release.ZipUrl = S(item, "browser_download_url");
						release.ZipSize = (item.TryGetValue("size", out var value2) ? Convert.ToInt64(value2) : 0);
						string text2 = S(item, "digest");
						if (text2 != null && text2.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
						{
							release.Sha256 = text2.Substring(7).ToLowerInvariant();
						}
						break;
					}
				}
			}
			if (release.Sha256 == null && release.ZipName != null)
			{
				string[] array = release.Notes.Split('\n');
				foreach (string text3 in array)
				{
					if (text3.IndexOf("sha256", StringComparison.OrdinalIgnoreCase) >= 0 && (text3.Contains(release.ZipName) || !release.Notes.Contains(".zip")))
					{
						Match match = Regex.Match(text3, "\\b[0-9a-fA-F]{64}\\b");
						if (match.Success)
						{
							release.Sha256 = match.Value.ToLowerInvariant();
							break;
						}
					}
				}
			}
			if (release.Version == null)
			{
				why = "the latest release has no version number";
				return null;
			}
			if (release.ZipName == null || Parse(release.ZipName) != release.Version)
			{
				why = "the release has no matching stability build";
				return null;
			}
			return release;
		}
		catch (WebException ex) when (((Func<bool>)delegate
		{
			// Could not convert BlockContainer to single expression
			HttpWebResponse obj = ex.Response as HttpWebResponse;
			return obj != null && obj.StatusCode == HttpStatusCode.NotFound;
		}).Invoke())
		{
			why = "no releases published yet";
			return null;
		}
		catch (Exception ex2)
		{
			why = "couldn't ask GitHub (" + (ex2.InnerException ?? ex2).Message + ")";
			return null;
		}
		static string S(IDictionary d, string k)
		{
			if (!d.Contains(k))
			{
				return null;
			}
			return d[k] as string;
		}
	}

	/// <summary>True if the release is newer than this version.</summary>
	public static bool IsNewer(Release r)
	{
		if (r?.Version != null)
		{
			return r.Version > (Parse(TABMP.ModInfo.DisplayVersion) ?? new Version(0, 0));
		}
		return false;
	}

	/// <summary>
	/// Downloads and installs a release; returns null on success, else the reason. Safety checks: the download must
	/// be on GitHub and not oversized, its SHA-256 must match (or the player accepts an unverified one), no zip entry
	/// may point outside the unpack folder, and it must contain the launcher exe and TABMP.Multiplayer.dll.
	/// <para>Files being replaced are moved to _old\&lt;time&gt; first rather than overwritten: Windows lets a running
	/// exe (this launcher) be moved but not overwritten. <see cref="CleanOld"/> removes them at the next start.</para>
	/// </summary>
	public static string Install(Release r, string modDir, Func<bool> askUnverified, Action<string> progress)
	{
		if (r.ZipUrl == null)
		{
			return "the release has no .zip to install - download it from the release page";
		}
		if (r.ZipSize > 314572800)
		{
			return "the release's .zip is unexpectedly large";
		}
		if (!r.ZipUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) && !r.ZipUrl.StartsWith("https://objects.githubusercontent.com/", StringComparison.OrdinalIgnoreCase))
		{
			return "the download isn't on GitHub - not installing";
		}
		string text = Path.Combine(modDir, "updates");
		Directory.CreateDirectory(text);
		string text2 = Path.Combine(text, Path.GetFileName(r.ZipName));
		progress("Downloading " + r.ZipName + "...");
		using (WebClient webClient = Client())
		{
			webClient.Headers[HttpRequestHeader.Accept] = "application/octet-stream";
			webClient.DownloadFile(r.ZipUrl, text2);
		}
		string text3;
		using (SHA256 sHA = SHA256.Create())
		{
			using FileStream inputStream = File.OpenRead(text2);
			text3 = string.Concat(from b in sHA.ComputeHash(inputStream)
				select b.ToString("x2"));
		}
		if (r.Sha256 != null)
		{
			if (text3 != r.Sha256)
			{
				try
				{
					File.Delete(text2);
				}
				catch
				{
				}
				return "the download's SHA-256 doesn't match the release's (" + text3.Substring(0, 12) + "... vs " + r.Sha256.Substring(0, 12) + "...) - not installing";
			}
		}
		else if (!askUnverified())
		{
			return "cancelled (the release publishes no checksum)";
		}
		progress("Unpacking...");
		string text4 = Path.Combine(text, "v" + r.Version);
		if (Directory.Exists(text4))
		{
			Directory.Delete(text4, recursive: true);
		}
		Directory.CreateDirectory(text4);
		string value = Path.GetFullPath(text4) + Path.DirectorySeparatorChar;
		using (ZipArchive zipArchive = ZipFile.OpenRead(text2))
		{
			foreach (ZipArchiveEntry entry in zipArchive.Entries)
			{
				if (!string.IsNullOrEmpty(entry.Name))
				{
					string fullPath = Path.GetFullPath(Path.Combine(text4, entry.FullName));
					if (!fullPath.StartsWith(value, StringComparison.OrdinalIgnoreCase))
					{
						return "the .zip has a file outside its folder (" + entry.FullName + ") - not installing";
					}
					Directory.CreateDirectory(Path.GetDirectoryName(fullPath));
					entry.ExtractToFile(fullPath, overwrite: true);
				}
			}
		}
		// The launcher was renamed after 0.13.8: a release has it under the new name or (older releases) the old one.
		string text5 = Directory.GetFiles(text4, ModInfo.LauncherExe, SearchOption.AllDirectories).FirstOrDefault() ?? Directory.GetFiles(text4, ModInfo.OldLauncherExe, SearchOption.AllDirectories).FirstOrDefault();
		if (text5 == null)
		{
			return "the .zip has no \"" + ModInfo.LauncherExe + "\" - not a TABMP release";
		}
		string directoryName = Path.GetDirectoryName(text5);
		if (!File.Exists(Path.Combine(directoryName, "TABMP.Multiplayer.dll")))
		{
			return "the .zip has no TABMP.Multiplayer.dll - not a TABMP release";
		}
		progress("Installing...");
		string path = Path.Combine(modDir, "_old", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
		// The player's own files (settings, game folder, map list, game info) and the runs and logs folders are never replaced.
		HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "TABMP.ini", "TABMP_launcher.ini", "TABMP_gamedir.txt", "TABMP_seeds.txt", "TABMP_gameinfo.txt" };
		string[] files = Directory.GetFiles(directoryName, "*", SearchOption.AllDirectories);
		foreach (string text6 in files)
		{
			string text7 = text6.Substring(directoryName.Length).TrimStart('\\', '/');
			if (!hashSet.Contains(text7) && !text7.StartsWith("runs", StringComparison.OrdinalIgnoreCase) && !text7.StartsWith("logs", StringComparison.OrdinalIgnoreCase))
			{
				string text8 = Path.Combine(modDir, text7);
				Directory.CreateDirectory(Path.GetDirectoryName(text8));
				if (File.Exists(text8))
				{
					string text9 = Path.Combine(path, text7);
					Directory.CreateDirectory(Path.GetDirectoryName(text9));
					File.Move(text8, text9);
				}
				File.Copy(text6, text8);
			}
		}
		// A release with the renamed launcher: the old-named exe and its .config go to _old too (a running exe can be
		// moved), so only one launcher is left in the mod folder.
		if (Path.GetFileName(text5) == ModInfo.LauncherExe)
		{
			string[] array2 = new string[2] { ModInfo.OldLauncherExe, ModInfo.OldLauncherExe + ".config" };
			foreach (string text10 in array2)
			{
				string text11 = Path.Combine(modDir, text10);
				if (File.Exists(text11))
				{
					string text12 = Path.Combine(path, text10);
					Directory.CreateDirectory(Path.GetDirectoryName(text12));
					File.Move(text11, text12);
				}
			}
		}
		try
		{
			Directory.Delete(text4, recursive: true);
			File.Delete(text2);
		}
		catch
		{
		}
		return null;
	}

	/// <summary>Deletes the files an earlier update moved aside (_old).</summary>
	public static void CleanOld(string modDir)
	{
		try
		{
			string path = Path.Combine(modDir, "_old");
			if (Directory.Exists(path))
			{
				Directory.Delete(path, recursive: true);
			}
		}
		catch
		{
		}
	}
}
