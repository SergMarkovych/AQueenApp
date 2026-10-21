using System.Reflection;
using System.Text.Json.Serialization;
using AQueen.App.Controllers;
using AQueen.Messages;
using AQueen.Types.Enums;
using Microsoft.AspNetCore.Mvc;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    // AB#808: the run API has no global enum converter, so an enum reachable from a
    // controller body is written in the format of its type-level [JsonConverter] — or as
    // a bare NUMBER if it has none. The roots are derived, not listed: every controller
    // action's parameters plus every method signature of the interfaces the controllers
    // are constructed with (their only data source — RunsController returns IRunFacade's
    // Result<T> values and errors). The walk covers nested records, generic arguments
    // (Task<Result<T>> unwraps to Result<T>, whose Value and Error are both bodies) and
    // polymorphic derived types, and fails on any enum without a converter.
    [TestClass]
    public class ApiEnumConverterCoverageTests
    {
        [TestMethod]
        public void EveryEnumReachableFromTheRunApi_HasATypeLevelJsonConverter()
        {
            // Arrange
            var enums = ReachableEnums(ApiRootTypes());
            Assert.IsTrue(
                enums.Contains(typeof(RunMode)) && enums.Contains(typeof(ActionKind)) && enums.Contains(typeof(RunSource)),
                "The walk must reach RunMode (RunRequestDto), ActionKind (ledger) and RunSource (RunMessage) or it proves nothing.");

            // Act
            var missing = enums
                .Where(e => e.GetCustomAttribute<JsonConverterAttribute>() is null)
                .Select(e => e.FullName)
                .ToList();

            // Assert
            Assert.AreEqual(
                0,
                missing.Count,
                $"API enums without a type-level [JsonConverter] serialize as numbers: {string.Join(", ", missing)}");
        }

        private static List<Type> ApiRootTypes()
        {
            var controllers = typeof(RunsController).Assembly.GetTypes()
                .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
                .ToList();
            Assert.IsTrue(controllers.Contains(typeof(RunsController)), "Controller discovery must find RunsController.");

            var actionSignatures = controllers
                .SelectMany(c => c.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly));

            var dependencySignatures = controllers
                .SelectMany(c => c.GetConstructors())
                .SelectMany(ctor => ctor.GetParameters())
                .Select(p => p.ParameterType)
                .Where(t => t.IsInterface)
                .Distinct()
                .SelectMany(t => t.GetMethods());

            return actionSignatures
                .Concat(dependencySignatures)
                .SelectMany(m => m.GetParameters().Select(p => p.ParameterType).Append(m.ReturnType))
                .Distinct()
                .ToList();
        }

        private static HashSet<Type> ReachableEnums(IEnumerable<Type> roots)
        {
            var ownAssemblies = new HashSet<Assembly> { typeof(RunMessage).Assembly, typeof(RunsController).Assembly };
            var seen = new HashSet<Type>();
            var enums = new HashSet<Type>();
            var pending = new Stack<Type>(roots);

            while (pending.Count > 0)
            {
                var type = pending.Pop();
                if (!seen.Add(type))
                {
                    continue;
                }

                if (Nullable.GetUnderlyingType(type) is { } underlying)
                {
                    pending.Push(underlying);
                    continue;
                }

                if (type.IsEnum)
                {
                    enums.Add(type);
                    continue;
                }

                if (type.IsArray)
                {
                    pending.Push(type.GetElementType());
                    continue;
                }

                if (type.IsGenericType)
                {
                    foreach (var argument in type.GetGenericArguments())
                    {
                        pending.Push(argument);
                    }
                }

                if (!ownAssemblies.Contains(type.Assembly))
                {
                    continue;
                }

                foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    pending.Push(property.PropertyType);
                }

                foreach (var derived in type.GetCustomAttributes<JsonDerivedTypeAttribute>())
                {
                    pending.Push(derived.DerivedType);
                }
            }

            return enums;
        }
    }
}
