// Weapon Tuning: guns that share their animations (WeaponTuningFile.animGroup). Saving one of them writes its animation
// layers and its left-hand grip pose into the others; sights, attachment points and the muzzle stay each gun's own.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Reconstruction.EditorTools
{
	public static class WeaponTuningShare
	{
		/// <summary>"Assets/.../weapon_rpk74m_545x39.tuning.json" -> "RPK74M".</summary>
		public static string NiceName(string path)
		{
			string n = Path.GetFileName(path).Replace(".tuning.json", "");
			if (n.StartsWith("weapon_"))
			{
				n = n.Substring(7);
			}
			int k = n.LastIndexOf('_');
			return (k > 0 ? n.Substring(0, k) : n).ToUpperInvariant();
		}

		/// <summary>Other weapons with the same source animations (an identical plan): their clips and bones match.</summary>
		public static List<string> Candidates(string path, WeaponTuningFile file)
		{
			List<string> found = new List<string>();
			string plan = ReadPlan(file);
			if (plan == null)
			{
				return found;
			}
			foreach (string f in WeaponTuning.FindFiles())
			{
				if (f != path && ReadPlan(WeaponTuning.Load(f)) == plan)
				{
					found.Add(f);
				}
			}
			return found;
		}

		private static string ReadPlan(WeaponTuningFile file)
		{
			string p = file == null || string.IsNullOrEmpty(file.animPlan) ? null : WeaponTuning.Abs(file.animPlan);
			return p != null && File.Exists(p) ? File.ReadAllText(p) : null;
		}

		/// <summary>The other weapons of the group.</summary>
		public static List<string> Members(string path, string group)
		{
			return string.IsNullOrEmpty(group) ? new List<string>()
				: WeaponTuning.FindFiles().Where(f => f != path && WeaponTuning.Load(f).animGroup == group).ToList();
		}

		/// <summary>Sets a weapon's group; a group of one ends.</summary>
		public static void SetGroup(string path, string group)
		{
			WeaponTuningFile f = WeaponTuning.Load(path);
			string old = f.animGroup;
			if (old == group)
			{
				return;
			}
			f.animGroup = group;
			WeaponTuning.SaveFile(path, f);
			List<string> rest = Members(path, old);
			if (rest.Count == 1)
			{
				SetGroup(rest[0], "");
			}
		}

		/// <summary>A copy of the tuning file before another weapon's animations replace its own.</summary>
		public static string Backup(string path)
		{
			string dir = WeaponTuning.Abs("PortWork/_tuning_backups");
			Directory.CreateDirectory(dir);
			string to = Path.Combine(dir, Path.GetFileName(path).Replace(".tuning.json", "") + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".json");
			File.Copy(WeaponTuning.Abs(path), to, true);
			return to;
		}

		/// <summary>Writes the animations of one weapon (as saved) into another.</summary>
		public static void Copy(string fromPath, string toPath)
		{
			WeaponTuningFile from = WeaponTuning.Load(fromPath), to = WeaponTuning.Load(toPath);
			List<string> log = new List<string>();
			WeaponTuning.Apply(from, log);
			to.animLayers = from.animLayers; // from is this call's own copy
			to.animOffsets = from.animOffsets;
			to.animWelds = from.animWelds;
			List<KeyValuePair<string, GripPose>> source = Grips(from);
			foreach (KeyValuePair<string, GripPose> grip in Grips(to))
			{
				GripPose match = source.Where(g => g.Value.GripType == grip.Value.GripType).Select(g => g.Value).FirstOrDefault();
				if (match == null)
				{
					continue;
				}
				Transform root = grip.Value.transform.root;
				Dictionary<string, Transform> bones = Bones(match.transform);
				foreach (KeyValuePair<string, Transform> bone in Bones(grip.Value.transform))
				{
					Transform s;
					if (!bones.TryGetValue(bone.Key, out s))
					{
						continue;
					}
					string path = WeaponTuning.PathOf(bone.Value, root);
					to.records.RemoveAll(r => r.prefab == grip.Key && r.path == path);
					to.records.Add(new WeaponTuningRecord { prefab = grip.Key, path = path, position = s.localPosition, rotation = s.localRotation });
				}
			}
			WeaponTuning.SaveFile(toPath, to);
			WeaponTuning.Apply(to, log);
			foreach (string l in log)
			{
				Debug.LogWarning("[WeaponTuning] " + l);
			}
		}

		private static List<KeyValuePair<string, GripPose>> Grips(WeaponTuningFile file)
		{
			List<KeyValuePair<string, GripPose>> grips = new List<KeyValuePair<string, GripPose>>();
			foreach (WeaponTuningPart part in file.parts)
			{
				GameObject asset = AssetDatabase.LoadAssetAtPath<GameObject>(part.prefab);
				if (asset != null)
				{
					grips.AddRange(asset.GetComponentsInChildren<GripPose>(true).Select(g => new KeyValuePair<string, GripPose>(part.prefab, g)));
				}
			}
			return grips;
		}

		/// <summary>palm, and every finger joint by finger number and place in the chain (the names differ between prefabs).</summary>
		private static Dictionary<string, Transform> Bones(Transform palm)
		{
			Dictionary<string, Transform> bones = new Dictionary<string, Transform>();
			bones["palm"] = palm;
			for (int i = 0; i < palm.childCount; i++)
			{
				Transform c = palm.GetChild(i);
				int k = c.name.IndexOf("Digit", StringComparison.Ordinal);
				if (k < 0 || k + 5 >= c.name.Length)
				{
					continue;
				}
				char digit = c.name[k + 5];
				for (int depth = 0; c != null; depth++)
				{
					bones[digit + "." + depth] = c;
					Transform next = null;
					for (int j = 0; j < c.childCount && next == null; j++)
					{
						next = c.GetChild(j).name.Contains("Digit") ? c.GetChild(j) : null;
					}
					c = next;
				}
			}
			return bones;
		}
	}
}
