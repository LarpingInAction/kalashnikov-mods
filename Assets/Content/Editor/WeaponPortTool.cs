// Weapon animator port (Recon SDK, Unity 5.3): rebuilds a weapon's AnimatorController from a plan.json written by
// Tools/port08/anim_plan.py, with placeholder clips ph_000..ph_NNN; after the bundle is built, Tools/port08/
// anim_transplant.py writes the original clips over the placeholders. Also batch entry points to create and build a mod.
//
// Batch (editor closed):
//   Unity.exe -batchmode -quit -projectPath <SDK> -executeMethod Reconstruction.EditorTools.WeaponPortTool.BuildController
//       -plan <plan.json> -out Assets/Content/port/<weapon>/Anim -name <controller name>
//   ... -executeMethod Reconstruction.EditorTools.WeaponPortTool.CreateModBatch -guid <guid> -modName <name> [-author <a>]
//   ... -executeMethod Reconstruction.EditorTools.WeaponPortTool.BuildModBatch -guid <guid>
//   ... -executeMethod Reconstruction.EditorTools.WeaponPortTool.ZipModBatch -guid <guid>
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Reconstruction.ModdingSdk;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace Reconstruction.EditorTools
{
	public static class WeaponPortTool
	{
		private static string Arg(string name)
		{
			string[] args = Environment.GetCommandLineArgs();
			for (int i = 0; i < args.Length - 1; i++)
			{
				if (args[i] == name)
				{
					return args[i + 1];
				}
			}
			return null;
		}

		private static void Fail(string message)
		{
			Debug.LogError("[WeaponPort] " + message);
			if (UnityEditorInternal.InternalEditorUtility.inBatchMode)
			{
				EditorApplication.Exit(1);
			}
		}

		private static double N(object o, double fallback)
		{
			JNum n = o as JNum;
			return (n != null) ? n.Value : fallback;
		}

		private static float Fl(JObj o, string key, float fallback)
		{
			return (o == null) ? fallback : (float)o.Num(key, fallback);
		}

		private static bool B(JObj o, string key)
		{
			if (o == null)
			{
				return false;
			}
			object v = o[key];
			if (v is bool)
			{
				return (bool)v;
			}
			return N(v, 0) != 0;
		}

		private static string S(JObj o, string key)
		{
			return (o == null) ? null : o.Str(key);
		}

		private static string EnsureFolder(string path)
		{
			path = path.Replace('\\', '/').TrimEnd('/');
			if (AssetDatabase.IsValidFolder(path))
			{
				return path;
			}
			string parent = Path.GetDirectoryName(path).Replace('\\', '/');
			EnsureFolder(parent);
			AssetDatabase.CreateFolder(parent, Path.GetFileName(path));
			return path;
		}

		// ------------------------------------------------------------------------------------------------ controller

		public static void BuildController()
		{
			string planPath = Arg("-plan");
			string outFolder = Arg("-out");
			string name = Arg("-name");
			if (planPath == null || outFolder == null || name == null)
			{
				Fail("-plan, -out and -name are needed");
				return;
			}
			try
			{
				string report = Build(planPath, outFolder, name);
				Debug.Log("[WeaponPort] " + report);
			}
			catch (Exception e)
			{
				Fail(e.ToString());
			}
		}

		public static string Build(string planPath, string outFolder, string name)
		{
			JObj plan = Json.Parse(File.ReadAllText(planPath)) as JObj;
			if (plan == null)
			{
				throw new Exception("plan.json could not be read");
			}
			outFolder = EnsureFolder(outFolder);
			string clipFolder = EnsureFolder(outFolder + "/placeholders");

			// placeholder clips: right length and loop flag; anim_transplant.py replaces their data by index (ph_NNN)
			List<object> clipInfos = plan.Arr("clips") ?? new List<object>();
			AnimationClip[] clips = new AnimationClip[clipInfos.Count];
			AssetDatabase.StartAssetEditing();
			try
			{
				for (int i = 0; i < clipInfos.Count; i++)
				{
					JObj info = clipInfos[i] as JObj;
					string clipName = "ph_" + i.ToString("000");
					string path = clipFolder + "/" + clipName + ".anim";
					AnimationClip clip = new AnimationClip();
					clip.name = clipName;
					float length = Mathf.Max(0.0001f, Fl(info, "length", 1f));
					AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("__placeholder", typeof(Transform), "m_LocalPosition.x"),
						AnimationCurve.Linear(0f, 0f, length, 0f));
					AnimationClipSettings settings = AnimationUtility.GetAnimationClipSettings(clip);
					settings.loopTime = B(info, "loop");
					AnimationUtility.SetAnimationClipSettings(clip, settings);
					if (AssetDatabase.LoadAssetAtPath(path, typeof(AnimationClip)) != null)
					{
						AssetDatabase.DeleteAsset(path);
					}
					AssetDatabase.CreateAsset(clip, path);
				}
			}
			finally
			{
				AssetDatabase.StopAssetEditing();
			}
			AssetDatabase.SaveAssets();
			for (int i = 0; i < clips.Length; i++)
			{
				clips[i] = AssetDatabase.LoadAssetAtPath(clipFolder + "/ph_" + i.ToString("000") + ".anim", typeof(AnimationClip)) as AnimationClip;
			}

			string ctrlPath = outFolder + "/" + name + ".controller";
			if (AssetDatabase.LoadAssetAtPath(ctrlPath, typeof(UnityEngine.Object)) != null)
			{
				AssetDatabase.DeleteAsset(ctrlPath);
			}
			AnimatorController ctrl = AnimatorController.CreateAnimatorControllerAtPath(ctrlPath);

			// parameters
			foreach (object po in plan.Arr("parameters") ?? new List<object>())
			{
				JObj p = (JObj)po;
				string type = S(p, "type");
				AnimatorControllerParameterType t = (type == "Int") ? AnimatorControllerParameterType.Int
					: (type == "Bool") ? AnimatorControllerParameterType.Bool
					: (type == "Trigger") ? AnimatorControllerParameterType.Trigger
					: AnimatorControllerParameterType.Float;
				ctrl.AddParameter(S(p, "name"), t);
			}
			AnimatorControllerParameter[] ps = ctrl.parameters;
			List<object> planParams = plan.Arr("parameters") ?? new List<object>();
			for (int i = 0; i < ps.Length && i < planParams.Count; i++)
			{
				JObj p = (JObj)planParams[i];
				object dv = p["default"];
				double d = (dv is bool) ? (((bool)dv) ? 1 : 0) : N(dv, 0);
				ps[i].defaultFloat = (float)d;
				ps[i].defaultInt = (int)d;
				ps[i].defaultBool = d != 0;
			}
			ctrl.parameters = ps;

			List<string> modelPaths = (plan.Arr("modelPaths") ?? new List<object>()).Select((object o) => o.ToString()).ToList();
			List<object> planLayers = plan.Arr("layers") ?? new List<object>();
			int stateCount = 0, transitionCount = 0, behaviourCount = 0;

			for (int li = 0; li < planLayers.Count; li++)
			{
				JObj L = (JObj)planLayers[li];
				if (li > 0)
				{
					ctrl.AddLayer(S(L, "name"));
				}
				AnimatorControllerLayer[] layers = ctrl.layers;
				AnimatorControllerLayer layer = layers[li];
				layer.name = S(L, "name");
				layer.defaultWeight = (li == 0) ? 1f : Fl(L, "weight", 1f);
				layer.blendingMode = ((int)L.Num("blending", 0) == 1) ? AnimatorLayerBlendingMode.Additive : AnimatorLayerBlendingMode.Override;
				layer.iKPass = B(L, "ikPass");
				List<object> mask = L.Arr("mask");
				if (mask != null)
				{
					HashSet<string> active = new HashSet<string>(mask.Select((object o) => o.ToString()));
					AvatarMask am = new AvatarMask();
					am.name = layer.name + "_mask";
					List<string> all = modelPaths.Union(active).ToList();
					am.transformCount = all.Count;
					for (int i = 0; i < all.Count; i++)
					{
						am.SetTransformPath(i, all[i]);
						am.SetTransformActive(i, active.Contains(all[i]));
					}
					AssetDatabase.AddObjectToAsset(am, ctrl);
					layer.avatarMask = am;
				}
				layers[li] = layer;
				ctrl.layers = layers;

				AnimatorStateMachine sm = ctrl.layers[li].stateMachine;
				Dictionary<string, AnimatorState> states = new Dictionary<string, AnimatorState>();
				List<object> planStates = L.Arr("states") ?? new List<object>();
				for (int si = 0; si < planStates.Count; si++)
				{
					JObj st = (JObj)planStates[si];
					AnimatorState s = sm.AddState(S(st, "name"), new Vector3(300 + (si % 6) * 260, 60 + (si / 6) * 70, 0));
					s.speed = Fl(st, "speed", 1f);
					s.cycleOffset = Fl(st, "cycleOffset", 0f);
					s.mirror = B(st, "mirror");
					s.writeDefaultValues = B(st, "writeDefaults");
					s.iKOnFeet = B(st, "ikOnFeet");
					s.tag = S(st, "tag") ?? "";
					string speedParam = S(st, "speedParam");
					if (!string.IsNullOrEmpty(speedParam))
					{
						s.speedParameterActive = true;
						s.speedParameter = speedParam;
					}
					string mirrorParam = S(st, "mirrorParam");
					if (!string.IsNullOrEmpty(mirrorParam))
					{
						s.mirrorParameterActive = true;
						s.mirrorParameter = mirrorParam;
					}
					string cycleParam = S(st, "cycleOffsetParam");
					if (!string.IsNullOrEmpty(cycleParam))
					{
						s.cycleOffsetParameterActive = true;
						s.cycleOffsetParameter = cycleParam;
					}
					s.motion = MakeMotion(st.Obj("motion"), clips, ctrl);
					foreach (object bo in st.Arr("behaviours") ?? new List<object>())
					{
						JObj b = (JObj)bo;
						if (S(b, "type") == "LActionState")
						{
							LActionState la = s.AddStateMachineBehaviour<LActionState>();
							JObj data = b.Obj("data");
							la.LayerWeight = Curve(data == null ? null : data.Obj("LayerWeight"));
							la.StartTreshold = Fl(data, "StartTreshold", 0.9f);
							behaviourCount++;
						}
						else
						{
							Debug.LogWarning("[WeaponPort] state " + s.name + ": behaviour " + S(b, "type") + " not rebuilt");
						}
					}
					states[s.name] = s;
					stateCount++;
				}
				string def = S(L, "defaultState");
				if (def != null && states.ContainsKey(def))
				{
					sm.defaultState = states[def];
				}
				foreach (object so in planStates)
				{
					JObj st = (JObj)so;
					AnimatorState s = states[S(st, "name")];
					foreach (object to in st.Arr("transitions") ?? new List<object>())
					{
						JObj t = (JObj)to;
						string dest = S(t, "dest");
						AnimatorStateTransition tr = (dest != null && states.ContainsKey(dest)) ? s.AddTransition(states[dest]) : s.AddExitTransition();
						SetTransition(tr, t);
						transitionCount++;
					}
				}
				foreach (object to in L.Arr("any") ?? new List<object>())
				{
					JObj t = (JObj)to;
					string dest = S(t, "dest");
					if (dest == null || !states.ContainsKey(dest))
					{
						continue;
					}
					AnimatorStateTransition tr = sm.AddAnyStateTransition(states[dest]);
					SetTransition(tr, t);
					tr.canTransitionToSelf = B(t, "toSelf");
					transitionCount++;
				}
				foreach (object eo in L.Arr("entry") ?? new List<object>())
				{
					JObj e = (JObj)eo;
					string dest = S(e, "dest");
					if (dest == null || !states.ContainsKey(dest))
					{
						continue;
					}
					AnimatorTransition tr = sm.AddEntryTransition(states[dest]);
					foreach (object co in e.Arr("conditions") ?? new List<object>())
					{
						JObj c = (JObj)co;
						tr.AddCondition(Mode(S(c, "mode")), Fl(c, "threshold", 0f), S(c, "param"));
					}
				}
			}
			EditorUtility.SetDirty(ctrl);

			// override controllers ("simple": the third-person variant)
			string ovReport = "";
			JObj overrides = plan.Obj("overrides");
			if (overrides != null)
			{
				foreach (string key in overrides.Keys)
				{
					string ovName = key.Contains("_simple") ? (name + "_simple.generated") : (name + "_" + key);
					AnimatorOverrideController ov = new AnimatorOverrideController();
					ov.runtimeAnimatorController = ctrl;
					AnimationClipPair[] pairs = ov.clips;
					int set = 0;
					foreach (object po in overrides.Arr(key) ?? new List<object>())
					{
						List<object> pair = (List<object>)po;
						int a = (int)N(pair[0], -1), b = (int)N(pair[1], -1);
						if (a < 0 || b < 0 || a >= clips.Length || b >= clips.Length)
						{
							continue;
						}
						for (int i = 0; i < pairs.Length; i++)
						{
							if (pairs[i].originalClip == clips[a])
							{
								pairs[i].overrideClip = clips[b];
								set++;
							}
						}
					}
					ov.clips = pairs;
					string ovPath = outFolder + "/" + ovName + ".overrideController";
					if (AssetDatabase.LoadAssetAtPath(ovPath, typeof(UnityEngine.Object)) != null)
					{
						AssetDatabase.DeleteAsset(ovPath);
					}
					AssetDatabase.CreateAsset(ov, ovPath);
					ovReport += " override " + ovPath + " (" + set + " clips)";
				}
			}
			AssetDatabase.SaveAssets();
			return "controller " + ctrlPath + ": " + ctrl.parameters.Length + " parameters, " + ctrl.layers.Length + " layers, " +
				stateCount + " states, " + transitionCount + " transitions, " + behaviourCount + " LActionState, " + clips.Length +
				" placeholder clips;" + ovReport;
		}

		private static AnimatorConditionMode Mode(string m)
		{
			switch (m)
			{
				case "If": return AnimatorConditionMode.If;
				case "IfNot": return AnimatorConditionMode.IfNot;
				case "Greater": return AnimatorConditionMode.Greater;
				case "Less": return AnimatorConditionMode.Less;
				case "NotEqual": return AnimatorConditionMode.NotEqual;
				default: return AnimatorConditionMode.Equals;
			}
		}

		private static void SetTransition(AnimatorStateTransition tr, JObj t)
		{
			foreach (object co in t.Arr("conditions") ?? new List<object>())
			{
				JObj c = (JObj)co;
				tr.AddCondition(Mode(S(c, "mode")), Fl(c, "threshold", 0f), S(c, "param"));
			}
			tr.duration = Fl(t, "duration", 0f);
			tr.offset = Fl(t, "offset", 0f);
			tr.exitTime = Fl(t, "exitTime", 0f);
			tr.hasExitTime = B(t, "hasExitTime");
			tr.hasFixedDuration = B(t, "fixedDuration");
			tr.interruptionSource = (TransitionInterruptionSource)(int)t.Num("interruption", 0);
			tr.orderedInterruption = !t.Has("ordered") || B(t, "ordered");
		}

		private static AnimationCurve Curve(JObj c)
		{
			AnimationCurve curve = new AnimationCurve();
			if (c == null)
			{
				curve.AddKey(0f, 1f);
				curve.AddKey(1f, 1f);
				return curve;
			}
			foreach (object ko in c.Arr("m_Curve") ?? new List<object>())
			{
				JObj k = (JObj)ko;
				curve.AddKey(new Keyframe(Fl(k, "time", 0f), Fl(k, "value", 0f), Fl(k, "inSlope", 0f), Fl(k, "outSlope", 0f)));
			}
			curve.preWrapMode = WrapMode.ClampForever;
			curve.postWrapMode = WrapMode.ClampForever;
			return curve;
		}

		private static Motion MakeMotion(JObj m, AnimationClip[] clips, AnimatorController ctrl)
		{
			if (m == null)
			{
				return null;
			}
			if (m.Has("clip"))
			{
				int i = (int)m.Num("clip", -1);
				return (i >= 0 && i < clips.Length) ? clips[i] : null;
			}
			JObj b = m.Obj("blend");
			if (b == null)
			{
				return null;
			}
			BlendTree bt = new BlendTree();
			bt.name = "Blend Tree";
			bt.hideFlags = HideFlags.HideInHierarchy;
			bt.blendType = (BlendTreeType)(int)b.Num("type", 0);
			bt.blendParameter = S(b, "param") ?? "";
			string py = S(b, "paramY");
			if (!string.IsNullOrEmpty(py) && py != "0")
			{
				bt.blendParameterY = py;
			}
			bt.useAutomaticThresholds = false;
			AssetDatabase.AddObjectToAsset(bt, ctrl);
			List<ChildMotion> children = new List<ChildMotion>();
			foreach (object co in b.Arr("children") ?? new List<object>())
			{
				JObj c = (JObj)co;
				JObj cm = c.Obj("motion");
				ChildMotion child = new ChildMotion();
				child.motion = MakeMotion(cm, clips, ctrl);
				child.threshold = Fl(c, "threshold", 0f);
				List<object> pos = c.Arr("position");
				child.position = (pos != null && pos.Count == 2) ? new Vector2((float)N(pos[0], 0), (float)N(pos[1], 0)) : Vector2.zero;
				child.timeScale = 1f;
				child.cycleOffset = Fl(cm, "cycleOffset", 0f);
				child.mirror = B(cm, "mirror");
				children.Add(child);
			}
			bt.children = children.ToArray();
			return bt;
		}

		// ------------------------------------------------------------------------------------------------ mods

		public static void CreateModBatch()
		{
			string guid = Arg("-guid");
			string error = ReconSdk.CreateMod(guid, Arg("-modName") ?? guid, Arg("-author") ?? "", "Made with the Recon Modding SDK");
			if (error != null && !error.EndsWith(" exists"))
			{
				Fail("create mod: " + error);
				return;
			}
			Debug.Log("[WeaponPort] mod " + guid + (error == null ? " created" : " already exists"));
		}

		public static void BuildModBatch()
		{
			string guid = Arg("-guid");
			WeaponTuning.ApplyAll(); // hand-made tuning (Weapon Tuning window) over the regenerated prefabs
			string report = ReconSdkBuild.Build(guid);
			Debug.Log("[WeaponPort] build report:\n" + report);
			if (report.Contains("ERROR"))
			{
				Fail("Build Mod reported errors");
			}
		}

		public static void ZipModBatch()
		{
			string guid = Arg("-guid");
			string output = ReconSdkBuild.Output(guid);
			string zip = Path.Combine(ReconSdk.BuildFolder, guid + ".zip");
			ReconSdkZip.Write(output, guid, zip);
			Debug.Log("[WeaponPort] zipped " + output + " to " + zip);
		}
	}
}
