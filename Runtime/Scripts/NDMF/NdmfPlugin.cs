#if UNITY_EDITOR
#if MODULAR
using nadena.dev.ndmf;
using Shell.Protector;
using UnityEngine;

[assembly: ExportsPlugin(typeof(NdmfPlugin))]

public class NdmfPlugin : Plugin<NdmfPlugin>
{
    sealed class BuildState
    {
        public DeferredPass Deferred;
    }

    protected override void Configure()
    {
        InPhase(BuildPhase.Transforming).
            AfterPlugin("nadena.dev.modular-avatar").
            AfterPlugin("io.github.azukimochi.light-limit-changer").
            Run("Encrypting2", ctx =>
            {
                Debug.Log("After encrypting Shell Protector");
                var shellProtector = ctx.AvatarRootObject.GetComponentInChildren<ShellProtector>(true);
                if (shellProtector)
                    ctx.GetState<BuildState>().Deferred = shellProtector.EncryptWithoutObfuscation(OriginalOf);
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
                ctx.GetState<BuildState>().Deferred?.Run(ctx.AvatarRootObject);
            });
    }

    public static Material OriginalOf(Material material)
    {
        return ObjectRegistry.GetReference(material)?.Object as Material;
    }
}
#endif
#endif
