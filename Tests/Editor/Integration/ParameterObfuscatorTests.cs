#if UNITY_EDITOR
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using VRC.SDK3.Dynamics.Contact.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;
using VRC.SDKBase;

namespace Shell.Protector.Tests.Integration
{
    public class ParameterObfuscatorTests
    {
        private readonly List<Object> sceneObjects = new List<Object>();
        private static UserKey Key => TestKeys.UserKey;
        private static string OwnKey => ParameterManager.GetKeyName(0, Key);
        private const string Salt = UserKey.SaltParameterPrefix + "00112233445566778899aabbccddeeff";

        [SetUp]
        public void SetUp()
        {
            TestAssetScope.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            TestAssetScope.DestroyObjects(sceneObjects);
            TestAssetScope.DeleteGeneratedRoot();
        }

        [Test]
        public void Obfuscate_RenamesWrittenParametersEverywhereTheyAreNamed()
        {
            Rig rig = CreateRig("Written");

            int renamed = Obfuscate(rig, "Haptic");

            Assert.That(renamed, Is.GreaterThan(0));
            string hat = Renamed(rig, "Hat");
            string blend = Renamed(rig, "Blend");
            string smooth = Renamed(rig, "JawSmooth");
            string driven = Renamed(rig, "Driven");
            string tail = Renamed(rig, "Tail");
            string boop = Renamed(rig, "Boop");

            AnimatorControllerParameter[] parameters = rig.Fx.parameters;
            Assert.That(parameters.Select(p => p.name), Is.SupersetOf(new[] { hat, blend, smooth, driven, tail + "_IsGrabbed", tail + "_Angle", boop }));
            Assert.That(rig.PhysBone.parameter, Is.EqualTo(tail));
            Assert.That(rig.Boop.parameter, Is.EqualTo(boop));

            AnimatorStateMachine machine = rig.Fx.layers[0].stateMachine;
            AnimatorState hatOn = machine.states.Single(s => s.state.name == "HatOn").state;
            AnimatorState idle = machine.states.Single(s => s.state.name == "Idle").state;
            Assert.That(idle.transitions.Single().conditions.Select(c => c.parameter), Is.EqualTo(new[] { hat, "GestureLeft" }));
            Assert.That(hatOn.speedParameter, Is.EqualTo(smooth));

            BlendTree tree = (BlendTree)machine.states.Single(s => s.state.name == "Tree").state.motion;
            Assert.That(tree.blendParameter, Is.EqualTo(blend));
            BlendTree direct = (BlendTree)tree.children[0].motion;
            Assert.That(direct.children[0].directBlendParameter, Is.EqualTo("JawOpen"), "Only OSC writes JawOpen.");

            var driver = idle.behaviours.OfType<VRCAvatarParameterDriver>().Single();
            Assert.That(driver.parameters.Select(p => p.name), Is.EqualTo(new[] { driven, "FT/v2/EyeLidLeft", OwnKey }));
            Assert.That(driver.parameters[1].source, Is.EqualTo("JawOpen"));

            AnimationClip smoothClip = (AnimationClip)hatOn.motion;
            Assert.That(smoothClip, Is.Not.SameAs(rig.SmoothClip));
            Assert.That(AnimationUtility.GetCurveBindings(smoothClip).Single(b => b.type == typeof(Animator)).propertyName, Is.EqualTo(smooth));
            Assert.That(AnimationUtility.GetCurveBindings(rig.SmoothClip).Single(b => b.type == typeof(Animator)).propertyName, Is.EqualTo("JawSmooth"));
        }

        [Test]
        public void Obfuscate_KeepsParametersThatComeFromOutsideTheAvatar()
        {
            Rig rig = CreateRig("Outside");

            Obfuscate(rig, "Haptic");

            string[] names = rig.Fx.parameters.Select(p => p.name).ToArray();
            Assert.That(names, Does.Contain("JawOpen"), "OSC-only input (face tracking)");
            Assert.That(names, Does.Contain("Tail_Wag"), "OSC-only input next to a PhysBone named Tail");
            Assert.That(names, Does.Contain("FT/v2/EyeLidLeft"), "default exclusion");
            Assert.That(names, Does.Contain("Haptic"), "user exclusion");
            Assert.That(names, Does.Contain("Haptic_SenderType"), "derived from an excluded receiver");
            Assert.That(names, Does.Contain("GestureLeft"), "VRChat built-in");
            Assert.That(names, Does.Contain("UnusedConstant"), "nothing writes it");
            Assert.That(names, Does.Contain(OwnKey), "ShellProtector's own key");
            Assert.That(rig.Haptic.parameter, Is.EqualTo("Haptic"));
        }

        [Test]
        public void Obfuscate_CopiesTheUsersMenusAndParametersAndKeepsThemInStep()
        {
            Rig rig = CreateRig("Assets");

            Obfuscate(rig, "Haptic");

            VRCExpressionParameters parameters = rig.Descriptor.expressionParameters;
            Assert.That(parameters, Is.Not.SameAs(rig.Parameters));
            Assert.That(rig.Parameters.parameters.Select(p => p.name), Does.Contain("Hat"), "the user's asset is unchanged");
            Assert.That(parameters.parameters.Select(p => p.name), Is.EquivalentTo(new[]
            {
                Renamed(rig, "Hat"), Renamed(rig, "Blend"), "JawOpen", "FT/v2/EyeLidLeft", Renamed(rig, "Driven"), "Tail_Wag", OwnKey, Salt,
            }));

            VRCExpressionsMenu menu = rig.Descriptor.expressionsMenu;
            Assert.That(menu, Is.Not.SameAs(rig.Menu));
            Assert.That(menu.controls[0].parameter.name, Is.EqualTo(Renamed(rig, "Hat")));
            Assert.That(menu.controls[1].subMenu, Is.Not.SameAs(rig.SubMenu));
            Assert.That(menu.controls[1].subMenu.controls[0].subParameters[0].name, Is.EqualTo(Renamed(rig, "Blend")));
            Assert.That(rig.Menu.controls[0].parameter.name, Is.EqualTo("Hat"));
            Assert.That(rig.SubMenu.controls[0].subParameters[0].name, Is.EqualTo("Blend"));
        }

        // VRChat keeps saved values by parameter name, so a name must come out the same on every upload.
        [Test]
        public void Obfuscate_GivesTheSameNamesOnEveryBuild()
        {
            Rig first = CreateRig("First");
            Rig second = CreateRig("Second");

            Obfuscate(first, "Haptic");
            Obfuscate(second, "Haptic");

            Assert.That(first.Fx.parameters.Select(p => p.name), Is.EqualTo(second.Fx.parameters.Select(p => p.name)));
            Assert.That(Renamed(first, "Hat"), Is.Not.EqualTo("Hat"));
        }

        private int Obfuscate(Rig rig, params string[] exclusions)
        {
            var writer = new AssetWriter();
            var paths = new OutputPaths(TestAssetScope.GeneratedRoot, rig.Root);
            paths.PrepareFolders(writer, false);
            rig.Before = rig.Fx.parameters.Select(p => p.name).ToArray();
            return ParameterObfuscator.Obfuscate(rig.Root, Key, exclusions, new ClipCopies(), paths, writer);
        }

        // The controller keeps its parameters in order, so the new name sits where the old one was.
        private static string Renamed(Rig rig, string name)
        {
            int index = System.Array.IndexOf(rig.Before, name);
            if (index >= 0)
                return rig.Fx.parameters[index].name;
            if (name == "Tail" || name == "Boop")
            {
                string derived = rig.Fx.parameters[System.Array.IndexOf(rig.Before, name + (name == "Tail" ? "_IsGrabbed" : "_SenderType"))].name;
                return derived.Substring(0, derived.LastIndexOf('_'));
            }
            Assert.Fail(name + " isn't a parameter of the rig");
            return null;
        }

        private Rig CreateRig(string name)
        {
            var rig = new Rig { Root = new GameObject(name + "Avatar") };
            sceneObjects.Add(rig.Root);
            string folder = TestAssetScope.GeneratedRoot + "/" + name;
            TestAssetScope.EnsureFolder(folder);

            AnimatorController fx = AnimatorController.CreateAnimatorControllerAtPath(folder + "/fx.controller");
            foreach (string bool_ in new[] { "Hat", "Tail_IsGrabbed", "Haptic" })
                fx.AddParameter(bool_, AnimatorControllerParameterType.Bool);
            foreach (string float_ in new[] { "Blend", "JawOpen", "JawSmooth", "FT/v2/EyeLidLeft", "Tail_Angle", "Tail_Wag", "Boop", "Boop_SenderType", "Haptic_SenderType", "UnusedConstant", OwnKey })
                fx.AddParameter(float_, AnimatorControllerParameterType.Float);
            fx.AddParameter("Driven", AnimatorControllerParameterType.Int);
            fx.AddParameter("GestureLeft", AnimatorControllerParameterType.Int);

            rig.SmoothClip = new AnimationClip { name = name + "Smooth" };
            AnimationUtility.SetEditorCurve(rig.SmoothClip, EditorCurveBinding.FloatCurve("", typeof(Animator), "JawSmooth"), AnimationCurve.Constant(0, 1, 1));
            rig.SmoothClip = AssetDatabase.LoadAssetAtPath<AnimationClip>(TestAssetScope.CreateAsset(rig.SmoothClip, name + "/smooth.anim"));

            AnimatorStateMachine machine = fx.layers[0].stateMachine;
            AnimatorState idle = machine.AddState("Idle");
            AnimatorState hatOn = machine.AddState("HatOn");
            hatOn.motion = rig.SmoothClip;
            hatOn.speedParameterActive = true;
            hatOn.speedParameter = "JawSmooth";
            AnimatorStateTransition transition = idle.AddTransition(hatOn);
            transition.AddCondition(AnimatorConditionMode.If, 0, "Hat");
            transition.AddCondition(AnimatorConditionMode.Equals, 1, "GestureLeft");
            var driver = idle.AddStateMachineBehaviour<VRCAvatarParameterDriver>();
            driver.parameters = new List<VRC_AvatarParameterDriver.Parameter>
            {
                new VRC_AvatarParameterDriver.Parameter { type = VRC_AvatarParameterDriver.ChangeType.Set, name = "Driven", value = 1 },
                new VRC_AvatarParameterDriver.Parameter { type = VRC_AvatarParameterDriver.ChangeType.Copy, name = "FT/v2/EyeLidLeft", source = "JawOpen" },
                new VRC_AvatarParameterDriver.Parameter { type = VRC_AvatarParameterDriver.ChangeType.Set, name = OwnKey, value = 1 },
            };

            BlendTree tree = new BlendTree { name = "Tree", blendType = BlendTreeType.Simple1D, blendParameter = "Blend" };
            AssetDatabase.AddObjectToAsset(tree, fx);
            BlendTree direct = new BlendTree { name = "Direct", blendType = BlendTreeType.Direct };
            AssetDatabase.AddObjectToAsset(direct, fx);
            direct.AddChild(rig.SmoothClip);
            ChildMotion[] children = direct.children;
            children[0].directBlendParameter = "JawOpen";
            direct.children = children;
            tree.AddChild(direct);
            machine.AddState("Tree").motion = tree;
            AssetDatabase.SaveAssets();
            rig.Fx = fx;

            rig.Parameters = ScriptableObject.CreateInstance<VRCExpressionParameters>();
            rig.Parameters.parameters = new[] { "Hat", "Blend", "JawOpen", "FT/v2/EyeLidLeft", "Driven", "Tail_Wag", OwnKey, Salt }
                .Select(n => new VRCExpressionParameters.Parameter { name = n, valueType = VRCExpressionParameters.ValueType.Float, networkSynced = true })
                .ToArray();
            rig.Parameters = AssetDatabase.LoadAssetAtPath<VRCExpressionParameters>(TestAssetScope.CreateAsset(rig.Parameters, name + "/parameters.asset"));

            rig.SubMenu = ScriptableObject.CreateInstance<VRCExpressionsMenu>();
            rig.SubMenu.controls.Add(new VRCExpressionsMenu.Control
            {
                name = "Radial",
                type = VRCExpressionsMenu.Control.ControlType.RadialPuppet,
                subParameters = new[] { new VRCExpressionsMenu.Control.Parameter { name = "Blend" } },
            });
            rig.SubMenu = AssetDatabase.LoadAssetAtPath<VRCExpressionsMenu>(TestAssetScope.CreateAsset(rig.SubMenu, name + "/sub.asset"));
            rig.Menu = ScriptableObject.CreateInstance<VRCExpressionsMenu>();
            rig.Menu.controls.Add(new VRCExpressionsMenu.Control
            {
                name = "Hat",
                type = VRCExpressionsMenu.Control.ControlType.Toggle,
                parameter = new VRCExpressionsMenu.Control.Parameter { name = "Hat" },
            });
            rig.Menu.controls.Add(new VRCExpressionsMenu.Control
            {
                name = "More",
                type = VRCExpressionsMenu.Control.ControlType.SubMenu,
                subMenu = rig.SubMenu,
            });
            rig.Menu = AssetDatabase.LoadAssetAtPath<VRCExpressionsMenu>(TestAssetScope.CreateAsset(rig.Menu, name + "/menu.asset"));

            rig.PhysBone = new GameObject("TailBone").AddComponent<VRCPhysBone>();
            rig.PhysBone.transform.SetParent(rig.Root.transform, false);
            rig.PhysBone.parameter = "Tail";
            rig.Boop = new GameObject("Boop").AddComponent<VRCContactReceiver>();
            rig.Boop.transform.SetParent(rig.Root.transform, false);
            rig.Boop.parameter = "Boop";
            rig.Haptic = new GameObject("Haptic").AddComponent<VRCContactReceiver>();
            rig.Haptic.transform.SetParent(rig.Root.transform, false);
            rig.Haptic.parameter = "Haptic";

            rig.Descriptor = rig.Root.AddComponent<VRCAvatarDescriptor>();
            rig.Descriptor.baseAnimationLayers = new VRCAvatarDescriptor.CustomAnimLayer[5];
            rig.Descriptor.baseAnimationLayers[4] = new VRCAvatarDescriptor.CustomAnimLayer
            {
                type = VRCAvatarDescriptor.AnimLayerType.FX,
                isDefault = false,
                animatorController = fx
            };
            rig.Descriptor.specialAnimationLayers = new VRCAvatarDescriptor.CustomAnimLayer[0];
            rig.Descriptor.customExpressions = true;
            rig.Descriptor.expressionParameters = rig.Parameters;
            rig.Descriptor.expressionsMenu = rig.Menu;
            return rig;
        }

        private class Rig
        {
            public GameObject Root;
            public VRCAvatarDescriptor Descriptor;
            public AnimatorController Fx;
            public AnimationClip SmoothClip;
            public VRCExpressionParameters Parameters;
            public VRCExpressionsMenu Menu;
            public VRCExpressionsMenu SubMenu;
            public VRCPhysBone PhysBone;
            public VRCContactReceiver Boop;
            public VRCContactReceiver Haptic;
            public string[] Before;
        }
    }
}
#endif
