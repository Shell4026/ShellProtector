#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;

namespace Shell.Protector.Tests.Integration
{
    public class AssetNameObfuscatorTests
    {
        private const string UserFolder = "AssetNamesUser";
        private readonly List<Object> sceneObjects = new List<Object>();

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
        public void Obfuscate_RenamesCopiesOfTheUsersMaterialsAndClipsAndKeepsSwapsInStep()
        {
            Rig rig = CreateRig();

            int renamed = Obfuscate(rig);

            Assert.That(renamed, Is.GreaterThan(0));
            Material material = rig.Body.sharedMaterial;
            Assert.That(material, Is.Not.SameAs(rig.UserMaterial));
            Assert.That(material.name, Is.Not.EqualTo("UserMaterial"));
            Assert.That(material.shader, Is.SameAs(rig.UserMaterial.shader), "shaders keep their names");
            Assert.That(rig.UserMaterial.name, Is.EqualTo("UserMaterial"));

            AnimatorStateMachine machine = rig.Fx.layers[0].stateMachine;
            AnimatorState on = machine.states.Select(s => s.state).Single(s => s.motion is AnimationClip clip && clip != rig.Proxy);
            var onClip = (AnimationClip)on.motion;
            Assert.That(onClip, Is.Not.SameAs(rig.UserClip));
            Assert.That(onClip.name, Is.Not.EqualTo("HatOn"));
            Assert.That(rig.UserClip.name, Is.EqualTo("HatOn"));
            ObjectReferenceKeyframe[] keys = AnimationUtility.GetObjectReferenceCurve(onClip, SwapBinding);
            Assert.That(keys[0].value, Is.SameAs(material), "the swap points at the renderer's copy");
            Assert.That(AnimationUtility.GetObjectReferenceCurve(rig.UserClip, SwapBinding)[0].value, Is.SameAs(rig.UserMaterial));

            BlendTree tree = machine.states.Select(s => s.state.motion).OfType<BlendTree>().Single();
            Assert.That(tree.children[0].motion, Is.SameAs(onClip), "a clip used twice gets one copy");
        }

        [Test]
        public void Obfuscate_RenamesTheAnimatorAndKeepsProxyAnimations()
        {
            Rig rig = CreateRig();

            Obfuscate(rig);

            AnimatorControllerLayer layer = rig.Fx.layers[0];
            Assert.That(layer.name, Is.Not.EqualTo("Hat Toggle"));
            Assert.That(layer.stateMachine.states.Select(s => s.state.name).Intersect(new[] { "Idle", "On", "Tree" }), Is.Empty);
            Assert.That(rig.Fx.name, Is.Not.EqualTo("FX"));
            Assert.That(layer.avatarMask, Is.Not.SameAs(rig.UserMask));
            Assert.That(rig.UserMask.name, Is.EqualTo("UserMask"));

            AnimatorState idle = layer.stateMachine.states.Select(s => s.state).Single(s => s.motion == rig.Proxy);
            Assert.That(idle.motion.name, Is.EqualTo("proxy_stand_still"), "VRChat replaces proxy_ animations by name");
        }

        [Test]
        public void Obfuscate_RenamesGeneratedAssetsInPlaceAndKeepsTheUsersMeshes()
        {
            Rig rig = CreateRig();

            Obfuscate(rig);

            // Renaming an asset reloads it, which can give it a new C# wrapper, so these compare the Unity objects.
            Assert.That(rig.Generated.sharedMaterial, Is.EqualTo(rig.GeneratedMaterial));
            AssertNamedLikeItsFile(rig.GeneratedMaterial, "GeneratedMaterial");
            AssertNamedLikeItsFile(rig.GeneratedTexture, "GeneratedTexture");
            Assert.That(rig.GeneratedMaterial.mainTexture, Is.EqualTo(rig.GeneratedTexture));

            Assert.That(rig.Body.sharedMesh, Is.SameAs(rig.UserMesh));
            Assert.That(rig.UserMesh.name, Is.EqualTo("UserMesh"), "copying a mesh costs a full copy");
            Assert.That(rig.GeneratedFilter.sharedMesh.name, Is.Not.EqualTo("BuildMesh"));
        }

        [Test]
        public void Obfuscate_CopiesTheUsersMenusAndParameters()
        {
            Rig rig = CreateRig();

            Obfuscate(rig);

            VRCExpressionsMenu menu = rig.Descriptor.expressionsMenu;
            Assert.That(menu, Is.Not.SameAs(rig.Menu));
            Assert.That(menu.name, Is.Not.EqualTo("Menu"));
            Assert.That(menu.controls[0].subMenu, Is.Not.SameAs(rig.SubMenu));
            Assert.That(menu.controls[0].subMenu.name, Is.Not.EqualTo("SubMenu"));
            Assert.That(menu.controls[0].name, Is.EqualTo("More"), "menu labels are shown in game");
            Assert.That(rig.Menu.controls[0].subMenu, Is.SameAs(rig.SubMenu));
            Assert.That(rig.Descriptor.expressionParameters, Is.Not.SameAs(rig.Parameters));
            Assert.That(rig.Parameters.name, Is.EqualTo("Parameters"));
        }

        private static readonly EditorCurveBinding SwapBinding =
            EditorCurveBinding.PPtrCurve("Body", typeof(SkinnedMeshRenderer), "m_Materials.Array.data[0]");

        private static void AssertNamedLikeItsFile(Object asset, string originalName)
        {
            string path = AssetDatabase.GetAssetPath(asset);
            Assert.That(asset.name, Is.Not.EqualTo(originalName));
            Assert.That(Path.GetFileNameWithoutExtension(path), Is.EqualTo(asset.name));
        }

        private static int Obfuscate(Rig rig)
        {
            return AssetNameObfuscator.Obfuscate(rig.Root, rig.Paths);
        }

        private Rig CreateRig()
        {
            var rig = new Rig { Root = new GameObject("AssetNamesAvatar") };
            sceneObjects.Add(rig.Root);
            TestAssetScope.EnsureFolder(TestAssetScope.GeneratedRoot + "/" + UserFolder);
            var writer = new AssetWriter();
            rig.Paths = new OutputPaths(TestAssetScope.GeneratedRoot, rig.Root);
            rig.Paths.PrepareFolders(writer, false);

            Shader shader = Shader.Find("Unlit/Texture");
            rig.UserMaterial = Load<Material>(new Material(shader) { name = "UserMaterial" }, "UserMaterial.mat");
            rig.UserMesh = Load<Mesh>(TestAssetScope.CreateBlendShapeQuadMesh(), "UserMesh.asset");
            rig.UserMesh.name = "UserMesh";
            rig.Body = new GameObject("Body").AddComponent<SkinnedMeshRenderer>();
            rig.Body.transform.SetParent(rig.Root.transform, false);
            rig.Body.sharedMesh = rig.UserMesh;
            rig.Body.sharedMaterial = rig.UserMaterial;

            // Assets this build wrote to the avatar's output folder.
            rig.GeneratedTexture = new Texture2D(4, 4);
            AssetDatabase.CreateAsset(rig.GeneratedTexture, rig.Paths.Tex + "/GeneratedTexture.asset");
            rig.GeneratedMaterial = new Material(shader) { mainTexture = rig.GeneratedTexture };
            AssetDatabase.CreateAsset(rig.GeneratedMaterial, rig.Paths.Mat + "/GeneratedMaterial.mat");
            rig.Generated = new GameObject("Generated").AddComponent<MeshRenderer>();
            rig.Generated.transform.SetParent(rig.Root.transform, false);
            rig.Generated.sharedMaterial = rig.GeneratedMaterial;
            rig.GeneratedFilter = rig.Generated.gameObject.AddComponent<MeshFilter>();
            rig.GeneratedFilter.sharedMesh = new Mesh { name = "BuildMesh" };
            sceneObjects.Add(rig.GeneratedFilter.sharedMesh);

            var userClip = new AnimationClip { name = "HatOn" };
            AnimationUtility.SetObjectReferenceCurve(userClip, SwapBinding, new[] { new ObjectReferenceKeyframe { time = 0, value = rig.UserMaterial } });
            rig.UserClip = Load<AnimationClip>(userClip, "HatOn.anim");
            rig.Proxy = Load<AnimationClip>(new AnimationClip { name = "proxy_stand_still" }, "proxy_stand_still.anim");
            rig.UserMask = Load<AvatarMask>(new AvatarMask { name = "UserMask" }, "UserMask.mask");

            // Modular Avatar's clone of the FX lives in memory until NDMF saves it.
            var fx = new AnimatorController { name = "FX" };
            fx.AddLayer("Hat Toggle");
            // The blend tree's default parameter; Unity logs an error when the controller doesn't have it.
            fx.AddParameter("Blend", AnimatorControllerParameterType.Float);
            AnimatorControllerLayer[] layers = fx.layers;
            layers[0].avatarMask = rig.UserMask;
            fx.layers = layers;
            AnimatorStateMachine machine = fx.layers[0].stateMachine;
            machine.AddState("Idle").motion = rig.Proxy;
            machine.AddState("On").motion = rig.UserClip;
            var tree = new BlendTree { name = "Blend", blendType = BlendTreeType.Direct };
            tree.AddChild(rig.UserClip);
            machine.AddState("Tree").motion = tree;
            rig.Fx = fx;
            sceneObjects.Add(fx);

            rig.SubMenu = Load<VRCExpressionsMenu>(Named(ScriptableObject.CreateInstance<VRCExpressionsMenu>(), "SubMenu"), "SubMenu.asset");
            var menu = Named(ScriptableObject.CreateInstance<VRCExpressionsMenu>(), "Menu");
            menu.controls.Add(new VRCExpressionsMenu.Control { name = "More", type = VRCExpressionsMenu.Control.ControlType.SubMenu, subMenu = rig.SubMenu });
            rig.Menu = Load<VRCExpressionsMenu>(menu, "Menu.asset");
            var parameters = Named(ScriptableObject.CreateInstance<VRCExpressionParameters>(), "Parameters");
            parameters.parameters = new VRCExpressionParameters.Parameter[0];
            rig.Parameters = Load<VRCExpressionParameters>(parameters, "Parameters.asset");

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
            rig.Descriptor.expressionsMenu = rig.Menu;
            rig.Descriptor.expressionParameters = rig.Parameters;
            return rig;
        }

        private static T Named<T>(T asset, string name) where T : Object
        {
            asset.name = name;
            return asset;
        }

        private static T Load<T>(Object asset, string fileName) where T : Object
        {
            return AssetDatabase.LoadAssetAtPath<T>(TestAssetScope.CreateAsset(asset, UserFolder + "/" + fileName));
        }

        private class Rig
        {
            public GameObject Root;
            public OutputPaths Paths;
            public VRCAvatarDescriptor Descriptor;
            public SkinnedMeshRenderer Body;
            public MeshRenderer Generated;
            public MeshFilter GeneratedFilter;
            public Material UserMaterial;
            public Mesh UserMesh;
            public Material GeneratedMaterial;
            public Texture2D GeneratedTexture;
            public AnimationClip UserClip;
            public AnimationClip Proxy;
            public AvatarMask UserMask;
            public AnimatorController Fx;
            public VRCExpressionsMenu Menu;
            public VRCExpressionsMenu SubMenu;
            public VRCExpressionParameters Parameters;
        }
    }
}
#endif
