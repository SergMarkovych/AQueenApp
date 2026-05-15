using System.Reflection;
using AQueen.App.Engine.ModelGateway;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // docs/03-runtime-security.md §13 requires zero references to Anthropic.*
    // types outside the AQueen.App.Engine.ModelGateway namespace. With the SDK
    // now a real dependency this guard is enforcing — AnthropicMessagesClient
    // is the sole SDK-aware type. Public-surface only; method bodies are out of
    // reach for plain reflection (an analyzer is the long-term home).
    [TestClass]
    public class AnthropicIsolationTests
    {
        private const string GatewayNamespace = "AQueen.App.Engine.ModelGateway";

        [TestMethod]
        public void NoAnthropicTypesReferencedOutsideModelGatewayNamespace()
        {
            var appAssembly = typeof(AnthropicModelGateway).Assembly;
            var violations = new List<string>();

            foreach (var type in appAssembly.GetTypes())
            {
                var ns = type.Namespace ?? string.Empty;
                if (ns.StartsWith(GatewayNamespace, StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (var referenced in EnumeratePublicSurface(type))
                {
                    var refNs = referenced.Namespace ?? string.Empty;
                    if (refNs.StartsWith("Anthropic", StringComparison.Ordinal))
                    {
                        violations.Add($"{type.FullName} -> {referenced.FullName}");
                    }
                }
            }

            Assert.IsTrue(
                violations.Count == 0,
                "Anthropic types referenced outside " + GatewayNamespace + ":\n  "
                + string.Join("\n  ", violations));
        }

        private static IEnumerable<Type> EnumeratePublicSurface(Type t)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic
                | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

            if (t.BaseType is not null)
            {
                yield return t.BaseType;
            }

            foreach (var i in t.GetInterfaces())
            {
                yield return i;
            }

            foreach (var f in t.GetFields(flags))
            {
                yield return f.FieldType;
            }

            foreach (var p in t.GetProperties(flags))
            {
                yield return p.PropertyType;
            }

            foreach (var ctor in t.GetConstructors(flags))
            {
                foreach (var par in ctor.GetParameters())
                {
                    yield return par.ParameterType;
                }
            }

            foreach (var m in t.GetMethods(flags))
            {
                yield return m.ReturnType;
                foreach (var par in m.GetParameters())
                {
                    yield return par.ParameterType;
                }
            }
        }
    }
}
