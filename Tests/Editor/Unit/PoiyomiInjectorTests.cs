#if UNITY_EDITOR
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace Shell.Protector.Tests.Unit
{
    public class PoiyomiInjectorTests
    {
        private const string WrappedFunction = @"
float RTWrapFunc(in float dt, in float w, in float norm)
{
    float cw = saturate(w);
    float o = (dt + cw) / ((1.0 + cw) * (1.0 + cw * norm));
    float flt = 1.0 - 0.85 * norm;
    if (w > 1.0)
    {
        o = lerp(o, flt, w - 1.0);
    }
	return o;
}";

        private const string VertexFunction = @"
VertexOut vert(appdata v)
{
    VertexOut o;
    PoiInitStruct(VertexOut, o);
    // A comment containing a closing brace: }
    /* A comment containing an opening brace: { */
    if (v.vertex.x > 0)
    {
        o.pos = v.vertex;
        return o;
    }
	return o;
}";

        [Test]
        public void InjectVertexDecryptionState_PreservesWrappedLightingAndOtherReturns()
        {
            const string otherFunction = "float4 other() { float4 o = 0; return o; }";
            string source = WrappedFunction + VertexFunction + WrappedFunction + otherFunction;

            string actual = Inject(source);

            Assert.That(Regex.Matches(actual, Regex.Escape(WrappedFunction)).Count, Is.EqualTo(2));
            Assert.That(actual, Does.EndWith(otherFunction));
            Assert.That(Regex.Matches(actual, @"o\.shellMeshKey = ShellPackMeshSecret\(v\.shellUvSecret\);").Count, Is.EqualTo(2));
            Assert.That(Regex.Matches(actual, @"o\.isDecrypted = IsDecrypted\(\);").Count, Is.EqualTo(2));
        }

        [TestCase("\n")]
        [TestCase("\r\n")]
        public void InjectVertexDecryptionState_HandlesEveryPassAndEarlyReturn(string newline)
        {
            string source = (VertexFunction + WrappedFunction + VertexFunction).Replace("\r\n", "\n").Replace("\n", newline);

            string actual = Inject(source);

            Assert.That(Regex.Matches(actual, @"o\.shellMeshKey = ShellPackMeshSecret\(v\.shellUvSecret\);\s*_ShellMeshSecret = o\.shellMeshKey;\s*o\.isDecrypted = IsDecrypted\(\);\s*return\s+o\s*;").Count,
                Is.EqualTo(4), "Each vertex return, including early returns, must carry the mesh secret and decryption state.");
        }

        [TestCase("v2f vert(appdata v)")]
        [TestCase("VertexOut vert(\n#ifndef POI_TESSELLATED\nappdata v\n#else\ntessAppData v\n#endif\n)")]
        public void InjectVertexDecryptionState_HandlesOlderPoiyomiSignatures(string signature)
        {
            string source = VertexFunction.Replace("VertexOut vert(appdata v)", signature);

            string actual = Inject(source);

            Assert.That(Regex.Matches(actual, @"o\.isDecrypted = IsDecrypted\(\);").Count, Is.EqualTo(2));
        }

        [Test]
        public void InjectVertexDecryptionState_WithoutVertexFunction_DoesNotModifySource()
        {
            Assert.That(Inject(WrappedFunction), Is.EqualTo(WrappedFunction));
        }

        [Test]
        public void InjectVertexDecryptionState_WithVertexDecryption_DecryptsFirstInEveryVertexFunction()
        {
            string source = VertexFunction + WrappedFunction + VertexFunction;

            string actual = Inject(source, true);

            Assert.That(Regex.Matches(actual, @"VertexOut\s+vert\(appdata v\)\s*\{\s*ShellDecryptVertex\(v\.vertex, v\.normal, v\.tangent, v\.shellVertexData, v\.shellUvSecret\);\s*VertexOut o;").Count,
                Is.EqualTo(2));
            Assert.That(Regex.Matches(actual, "ShellDecryptVertex").Count, Is.EqualTo(2));
        }

        [Test]
        public void InjectVertexDecryptionState_WithVertexDecryption_DecryptsInLilFurGeometryPasses()
        {
            const string furVertex = "\nPoiVertToGeoLilFur vert(appdata v)\n{\n    PoiVertToGeoLilFur o;\n    return o;\n}";

            string actual = Inject(furVertex, true);

            Assert.That(actual, Does.Match(@"PoiVertToGeoLilFur vert\(appdata v\)\s*\{\s*ShellDecryptVertex\(v\.vertex, v\.normal, v\.tangent, v\.shellVertexData, v\.shellUvSecret\);\s*PoiVertToGeoLilFur o;"));
            Assert.That(actual, Does.Not.Contain("isDecrypted"));
        }

        [Test]
        public void InjectVertexDecryptionState_WithoutVertexDecryption_LeavesTheVertex()
        {
            Assert.That(Inject(VertexFunction), Does.Not.Contain("ShellDecryptVertex"));
        }

        [Test]
        public void InjectVertexDecryptionState_WithOtherInput_DoesNotDecryptTheVertex()
        {
            string source = VertexFunction.Replace("appdata v", "appdata_full v");

            Assert.That(Inject(source, true), Does.Not.Contain("ShellDecryptVertex"));
        }

        [TestCase("#pragma vertex vert\nstruct appdata\n{\n};\nVertexOut vert(appdata v) {}", true)]
        [TestCase("#pragma vertex vert\n#pragma vertex vert\nstruct appdata\n{\n};", true)]
        [TestCase("#pragma vertex vert\n#pragma vertex poiOutlineLayerVert__1\nstruct appdata\n{\n};\nVertexOut vert(appdata v) {}", true)]
        [TestCase("#pragma vertex vertPrePass\n#pragma hull hull\nstruct appdata\n{\n};\nVertexOut vert(appdata v) {}", false)]
        [TestCase("#pragma vertex vert\nstruct appdata\n{\n};\nVertexOut vert(appdata_full v) {}", false)]
        [TestCase("#pragma vertex vert\nstruct appdata\n{\n};\nPoiVertToGeoLilFur vert(appdata v) {}\nv2f vert(appdata_base v) {}", false)]
        [TestCase("#pragma vertex vert\nstruct v2f\n{\n};", false)]
        [TestCase("struct appdata\n{\n};", false)]
        public void SupportsVertexDecryption_OnlyForPlainVertFunctions(string source, bool expected)
        {
            MethodInfo method = typeof(PoiyomiInjector).GetMethod("SupportsVertexDecryption",
                BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null);
            Assert.That((bool)method.Invoke(null, new object[] { source }), Is.EqualTo(expected));
            Assert.That((bool)method.Invoke(null, new object[] { source.Replace("\n", "\r\n") }), Is.EqualTo(expected));
        }

        private static string Inject(string source, bool decryptVertices = false)
        {
            MethodInfo method = typeof(PoiyomiInjector).GetMethod("InjectVertexDecryptionState",
                BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null);
            return (string)method.Invoke(null, new object[] { source, decryptVertices });
        }
    }
}
#endif
