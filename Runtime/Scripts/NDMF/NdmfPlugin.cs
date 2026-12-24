#if UNITY_EDITOR
#if MODULAR_AVATAR
using nadena.dev.ndmf;
using Shell.Protector;
using UnityEngine;

[assembly: ExportsPlugin(typeof(NdmfPlugin))]

public class NdmfPlugin : Plugin<NdmfPlugin>
{
    sealed class BuildState
    {
        public DeferredPass Deferred;
        public bool MenuInstalled;
        public MaterialSnapshot MaterialSnapshot;
    }

    protected override void Configure()
    {
        // Snapshot renderer materials before Generating plugins (NyaPPu.LightController, SeeThroughHair)
        // replace them with copies that aren't registered in NDMF's ObjectRegistry.
        InPhase(BuildPhase.Resolving).
            AfterPlugin("nadena.dev.modular-avatar").
            Run("Snapshotting renderer materials", ctx =>
            {
                var shellProtector = ctx.AvatarRootObject.GetComponentInChildren<ShellProtector>(true);
                if (shellProtector != null)
                    ctx.GetState<BuildState>().MaterialSnapshot = MaterialCopies.Capture(ctx.AvatarRootObject);
            });

        // Attach the MA Menu Installer before Modular Avatar's Transforming phase runs MenuInstallPluginPass.
        InPhase(BuildPhase.Generating).
            Run("Installing ShellProtector broadcast menu", ctx =>
            {
                var shellProtector = ctx.AvatarRootObject.GetComponentInChildren<ShellProtector>(true);
                if (shellProtector == null || !shellProtector.EnableBroadcastControl || ParameterManager.IsOscMultiplexed(shellProtector.SyncSize))
                    return;

                shellProtector.EnsureParameterSalt();
                KeyBroadcastMenu.Install(ctx.AvatarRootObject, shellProtector.GetUserKey(), null, null, saveAsAsset: false, useModularAvatar: true, shellProtector.BroadcastMenuTarget);
                ctx.GetState<BuildState>().MenuInstalled = true;
            });

        InPhase(BuildPhase.Transforming).
            AfterPlugin("nadena.dev.modular-avatar").
            AfterPlugin("io.github.azukimochi.light-limit-changer").
            AfterPlugin("NyaPPu.LightController").
            Run("Encrypting2", ctx =>
            {
                Debug.Log("After encrypting Shell Protector");
                var shellProtector = ctx.AvatarRootObject.GetComponentInChildren<ShellProtector>(true);
                if (shellProtector)
                {
                    var state = ctx.GetState<BuildState>();
                    var originalOf = MaterialCopies.CombineOriginalLookup(ctx.AvatarRootObject, state.MaterialSnapshot, OriginalOf);
                    state.Deferred = shellProtector.EncryptWithoutObfuscation(originalOf, state.MenuInstalled);
                }
            });

        // Rewrites material swaps and resting-state materials that VRCFury added between Transforming and Optimizing,
        // before Avatar Optimizer clones or strips materials and parses the FX.
        InPhase(BuildPhase.Optimizing).
            BeforePlugin("com.anatawa12.avatar-optimizer").
            Run("Rewriting post-VRCFury material swaps", ctx =>
            {
                ctx.GetState<BuildState>().Deferred?.RunMaterialRewrites(ctx.AvatarRootObject, OriginalOf);
            });

        // Runs in PlatformFinish so every optimizer and name-based validator (such as FermataFT's output validation)
        // finishes before blendshapes are renamed, and after VRChatPasses (CheckMipStreamingPass) so
        // VirtualControllerContext doesn't reopen afterwards and overwrite the obfuscated FX clips.
        InPhase(BuildPhase.PlatformFinish).
            AfterPlugin("nadena.dev.ndmf.InternalPasses").
            AfterPlugin("com.fermatashop.fermata-ft.named-fx-layer-controls").
            AfterPlugin("com.fermatashop.fermata-ft.native-modular").
            AfterPlugin("io.github.azukimochi.light-limit-changer").
            AfterPlugin("nadena.dev.ndmf.VRChat.VRChatPasses").
            Run("Obfuscating blendshapes and rewriting material swaps", ctx =>
            {
                var deferred = ctx.GetState<BuildState>().Deferred;
                if (deferred != null)
                    deferred.Run(ctx.AvatarRootObject, OriginalOf);
                else
                    BuildValidation.RepairManualBindings(ctx.AvatarRootObject);
            });
    }

    public static Material OriginalOf(Material material)
    {
        return ObjectRegistry.GetReference(material)?.Object as Material;
    }
}
#endif
#endif
