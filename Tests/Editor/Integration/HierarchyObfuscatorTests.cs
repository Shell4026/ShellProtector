#if UNITY_EDITOR
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

namespace Shell.Protector.Tests.Integration
{
    public class HierarchyObfuscatorTests
    {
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
        public void Obfuscate_RenamesTheHierarchyAndKeepsTheHumanoidMapping()
        {
            Rig rig = CreateRig("Humanoid");
            Transform hips = rig.Animator.GetBoneTransform(HumanBodyBones.Hips);
            Transform head = rig.Animator.GetBoneTransform(HumanBodyBones.Head);
            Avatar originalAvatar = rig.Animator.avatar;

            int renamed = Obfuscate(rig.Root, preserveMmd: true);

            Assert.That(renamed, Is.GreaterThan(0));
            Assert.That(hips.name, Is.Not.EqualTo("Hips"));
            Assert.That(rig.Hat.name, Is.Not.EqualTo("Hat"));
            Assert.That(rig.Root.name, Is.EqualTo("HumanoidAvatar"));
            Assert.That(rig.Root.transform.Find("Body"), Is.Not.Null, "MMD worlds animate Body by path.");

            Avatar rebuilt = rig.Animator.avatar;
            Assert.That(rebuilt, Is.Not.SameAs(originalAvatar));
            Assert.That(rebuilt.isValid && rebuilt.isHuman, Is.True);
            Assert.That(AssetDatabase.GetAssetPath(rebuilt), Does.StartWith(TestAssetScope.GeneratedRoot));
            Assert.That(rig.Animator.GetBoneTransform(HumanBodyBones.Hips), Is.SameAs(hips));
            Assert.That(rig.Animator.GetBoneTransform(HumanBodyBones.Head), Is.SameAs(head));
            Assert.That(rig.Root.transform.GetChild(0), Is.SameAs(rig.FirstChild), "Root children keep their order.");
        }

        [Test]
        public void Obfuscate_RewritesClipsMasksAndAudioPathsWithoutChangingTheOriginals()
        {
            Rig rig = CreateRig("Paths");
            AnimationClip originalClip = rig.Clip;
            AvatarMask originalMask = rig.Mask;
            string[] originalClipPaths = AllBindings(originalClip).Select(b => b.path).ToArray();

            Obfuscate(rig.Root, preserveMmd: false);

            Assert.That(rig.Root.transform.Find("Body"), Is.Null);
            AnimatorControllerLayer layer = rig.Fx.layers[0];
            AnimationClip clip = (AnimationClip)layer.stateMachine.states[0].state.motion;
            Assert.That(clip, Is.Not.SameAs(originalClip));
            Assert.That(AllBindings(clip).Count(), Is.EqualTo(originalClipPaths.Length));
            foreach (EditorCurveBinding binding in AllBindings(clip))
                Assert.That(AnimationUtility.GetAnimatedObject(rig.Root, binding), Is.Not.Null, binding.path + " " + binding.propertyName);
            Assert.That(AllBindings(originalClip).Select(b => b.path), Is.EqualTo(originalClipPaths));

            BlendTree tree = (BlendTree)layer.stateMachine.states[1].state.motion;
            foreach (EditorCurveBinding binding in AllBindings((AnimationClip)tree.children[0].motion))
                Assert.That(AnimationUtility.GetAnimatedObject(rig.Root, binding), Is.Not.Null, binding.path);

            Assert.That(layer.avatarMask, Is.Not.SameAs(originalMask));
            for (int i = 0; i < layer.avatarMask.transformCount; ++i)
                Assert.That(rig.Root.transform.Find(layer.avatarMask.GetTransformPath(i)), Is.Not.Null);
            Assert.That(originalMask.GetTransformPath(1), Is.EqualTo("Armature"));

            var playAudio = layer.stateMachine.states[0].state.behaviours.OfType<VRCAnimatorPlayAudio>().Single();
            Assert.That(rig.Root.transform.Find(playAudio.SourcePath), Is.SameAs(rig.Hat));
        }

        // A child Animator's controller has paths relative to it and isn't rewritten.
        [Test]
        public void Obfuscate_KeepsTheNamesUnderAChildAnimator()
        {
            Rig rig = CreateRig("Nested");

            Obfuscate(rig.Root, preserveMmd: true);

            Assert.That(rig.Gimmick.name, Is.Not.EqualTo("Gimmick"));
            Assert.That(rig.GimmickInner.name, Is.EqualTo("Inner"));
        }

        private int Obfuscate(GameObject avatar, bool preserveMmd)
        {
            var writer = new AssetWriter();
            var paths = new OutputPaths(TestAssetScope.GeneratedRoot, avatar);
            paths.PrepareFolders(writer, false);
            return HierarchyObfuscator.Obfuscate(avatar, preserveMmd, new ClipCopies(), paths, writer);
        }

        private static IEnumerable<EditorCurveBinding> AllBindings(AnimationClip clip)
        {
            return AnimationUtility.GetCurveBindings(clip).Concat(AnimationUtility.GetObjectReferenceCurveBindings(clip));
        }

        private Rig CreateRig(string name)
        {
            // Named like an FBX's root while the Avatar is built, then renamed, as an imported model placed in a scene is.
            GameObject root = new GameObject("base");
            sceneObjects.Add(root);
            var rig = new Rig { Root = root };

            var skeleton = new List<SkeletonBone> { Skeleton(root.transform) };
            var human = new List<HumanBone>();
            Transform Bone(string boneName, Transform parent, Vector3 position, HumanBodyBones? humanBone = null)
            {
                Transform t = new GameObject(boneName).transform;
                t.SetParent(parent, false);
                t.localPosition = position;
                skeleton.Add(Skeleton(t));
                if (humanBone.HasValue)
                {
                    var bone = new HumanBone { boneName = boneName, humanName = HumanTrait.BoneName[(int)humanBone.Value] };
                    bone.limit.useDefaultValues = true;
                    human.Add(bone);
                }
                return t;
            }

            Transform armature = Bone("Armature", root.transform, Vector3.zero);
            Transform hips = Bone("Hips", armature, new Vector3(0, 1, 0), HumanBodyBones.Hips);
            Transform spine = Bone("Spine", hips, new Vector3(0, 0.1f, 0), HumanBodyBones.Spine);
            Transform chest = Bone("Chest", spine, new Vector3(0, 0.15f, 0), HumanBodyBones.Chest);
            Transform neck = Bone("Neck", chest, new Vector3(0, 0.2f, 0), HumanBodyBones.Neck);
            Transform head = Bone("Head", neck, new Vector3(0, 0.1f, 0), HumanBodyBones.Head);
            foreach (var (side, x) in new[] { ("Left", -1f), ("Right", 1f) })
            {
                bool left = side == "Left";
                Transform upperLeg = Bone(side + "UpperLeg", hips, new Vector3(0.1f * x, -0.05f, 0), left ? HumanBodyBones.LeftUpperLeg : HumanBodyBones.RightUpperLeg);
                Transform lowerLeg = Bone(side + "LowerLeg", upperLeg, new Vector3(0, -0.45f, 0), left ? HumanBodyBones.LeftLowerLeg : HumanBodyBones.RightLowerLeg);
                Bone(side + "Foot", lowerLeg, new Vector3(0, -0.45f, 0.05f), left ? HumanBodyBones.LeftFoot : HumanBodyBones.RightFoot);
                Transform upperArm = Bone(side + "UpperArm", chest, new Vector3(0.15f * x, 0.15f, 0), left ? HumanBodyBones.LeftUpperArm : HumanBodyBones.RightUpperArm);
                Transform lowerArm = Bone(side + "LowerArm", upperArm, new Vector3(0.25f * x, 0, 0), left ? HumanBodyBones.LeftLowerArm : HumanBodyBones.RightLowerArm);
                Bone(side + "Hand", lowerArm, new Vector3(0.25f * x, 0, 0), left ? HumanBodyBones.LeftHand : HumanBodyBones.RightHand);
            }

            var description = new HumanDescription
            {
                skeleton = skeleton.ToArray(),
                human = human.ToArray(),
                upperArmTwist = 0.5f,
                lowerArmTwist = 0.5f,
                upperLegTwist = 0.5f,
                lowerLegTwist = 0.5f,
                armStretch = 0.05f,
                legStretch = 0.05f,
                feetSpacing = 0f,
            };
            Avatar avatar = AvatarBuilder.BuildHumanAvatar(root, description);
            Assume.That(avatar != null && avatar.isValid && avatar.isHuman, "Unity couldn't build the test humanoid.");
            avatar.name = name + "Avatar";
            root.name = name + "Avatar";
            TestAssetScope.CreateAsset(avatar, name + "/avatar.asset");
            rig.Animator = root.AddComponent<Animator>();
            rig.Animator.avatar = avatar;

            // An outfit merged after import, with a bone named like the avatar's: BuildHumanAvatar takes the first match by
            // name, and this one comes first.
            Transform outfit = new GameObject("Outfit").transform;
            outfit.SetParent(root.transform, false);
            outfit.SetAsFirstSibling();
            rig.FirstChild = outfit;
            new GameObject("Hips").transform.SetParent(outfit, false);

            Transform hair = new GameObject("Hair").transform;
            hair.SetParent(head, false);
            Transform body = new GameObject("Body").transform;
            body.SetParent(root.transform, false);
            body.gameObject.AddComponent<SkinnedMeshRenderer>();
            Transform props = new GameObject("Props").transform;
            props.SetParent(root.transform, false);
            rig.Hat = new GameObject("Hat").transform;
            rig.Hat.SetParent(props, false);
            rig.Hat.gameObject.AddComponent<AudioSource>();
            rig.Gimmick = new GameObject("Gimmick").transform;
            rig.Gimmick.SetParent(root.transform, false);
            rig.Gimmick.gameObject.AddComponent<Animator>();
            rig.GimmickInner = new GameObject("Inner").transform;
            rig.GimmickInner.SetParent(rig.Gimmick, false);

            string hairPath = AnimationUtility.CalculateTransformPath(hair, root.transform);
            var clip = new AnimationClip { name = name + "Clip" };
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(hairPath, typeof(GameObject), "m_IsActive"), AnimationCurve.Constant(0, 1, 0));
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Props/Hat", typeof(Transform), "m_LocalScale.x"), AnimationCurve.Constant(0, 1, 2));
            AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve("Body", typeof(SkinnedMeshRenderer), "m_Materials.Array.data[0]"),
                new[] { new ObjectReferenceKeyframe { time = 0, value = null } });
            rig.Clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(TestAssetScope.CreateAsset(clip, name + "/clip.anim"));

            var treeClip = new AnimationClip { name = name + "TreeClip" };
            AnimationUtility.SetEditorCurve(treeClip, EditorCurveBinding.FloatCurve("Gimmick/Inner", typeof(GameObject), "m_IsActive"), AnimationCurve.Constant(0, 1, 0));
            treeClip = AssetDatabase.LoadAssetAtPath<AnimationClip>(TestAssetScope.CreateAsset(treeClip, name + "/tree.anim"));

            var mask = new AvatarMask { name = name + "Mask" };
            mask.transformCount = 3;
            mask.SetTransformPath(0, "");
            mask.SetTransformPath(1, "Armature");
            mask.SetTransformPath(2, "Armature/Hips");
            rig.Mask = AssetDatabase.LoadAssetAtPath<AvatarMask>(TestAssetScope.CreateAsset(mask, name + "/mask.mask"));

            string controllerPath = TestAssetScope.GeneratedRoot + "/" + name + "/fx.controller";
            AnimatorController fx = AnimatorController.CreateAnimatorControllerAtPath(controllerPath);
            AnimatorControllerLayer[] layers = fx.layers;
            layers[0].avatarMask = rig.Mask;
            fx.layers = layers;
            AnimatorState state = fx.layers[0].stateMachine.AddState("Clip");
            state.motion = rig.Clip;
            state.AddStateMachineBehaviour<VRCAnimatorPlayAudio>().SourcePath = "Props/Hat";
            BlendTree tree = new BlendTree { name = name + "Tree", blendType = BlendTreeType.Direct };
            AssetDatabase.AddObjectToAsset(tree, fx);
            tree.AddChild(treeClip);
            fx.layers[0].stateMachine.AddState("Tree").motion = tree;
            AssetDatabase.SaveAssets();
            rig.Fx = fx;

            VRCAvatarDescriptor descriptor = root.AddComponent<VRCAvatarDescriptor>();
            descriptor.baseAnimationLayers = new VRCAvatarDescriptor.CustomAnimLayer[5];
            descriptor.baseAnimationLayers[4] = new VRCAvatarDescriptor.CustomAnimLayer
            {
                type = VRCAvatarDescriptor.AnimLayerType.FX,
                isDefault = false,
                animatorController = fx
            };
            descriptor.specialAnimationLayers = new VRCAvatarDescriptor.CustomAnimLayer[0];
            return rig;
        }

        // The model importer also fills the internal parentName, which BuildHumanAvatar checks against the hierarchy.
        private static readonly FieldInfo SkeletonParentName = typeof(SkeletonBone).GetField("parentName", BindingFlags.Instance | BindingFlags.NonPublic);

        private static SkeletonBone Skeleton(Transform t)
        {
            object bone = new SkeletonBone { name = t.name, position = t.localPosition, rotation = t.localRotation, scale = t.localScale };
            if (t.parent != null)
                SkeletonParentName?.SetValue(bone, t.parent.name);
            return (SkeletonBone)bone;
        }

        private class Rig
        {
            public GameObject Root;
            public Animator Animator;
            public Transform FirstChild;
            public Transform Hat;
            public Transform Gimmick;
            public Transform GimmickInner;
            public AnimationClip Clip;
            public AvatarMask Mask;
            public AnimatorController Fx;
        }
    }
}
#endif
