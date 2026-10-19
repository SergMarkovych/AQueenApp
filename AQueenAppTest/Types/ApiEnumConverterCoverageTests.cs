using System.Reflection;
using System.Text.Json.Serialization;
using AQueen.App.Controllers;
using AQueen.Dto;
using AQueen.Messages;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    // AB#808: the run API has no global enum converter, so an enum reachable from a
    // controller DTO is written in the format of its type-level [JsonConverter] — or as
    // a bare NUMBER if it has none. This walks every API body type (including nested
    // records and polymorphic derived types) and fails on any enum without one.
    [TestClass]
    public class ApiEnumConverterCoverageTests
    {
        private static readonly Type[] ApiBodyTypes =
        [
            typeof(RunRequestDto),
            typeof(RunAnswerDto),
            typeof(RunAcceptedMessage),
            typeof(RunMessage),
            typeof(ExecutionLedgerEntry),
            typeof(ResultError),
        ];

        [TestMethod]
        public void EveryEnumReachableFromTheRunApi_HasATypeLevelJsonConverter()
        {
            // Arrange
            var enums = ReachableEnums(ApiBodyTypes);
            Assert.IsTrue(
                enums.Contains(typeof(RunMode)) && enums.Contains(typeof(ActionKind)),
                "The walk must reach RunMode (RunRequestDto) and ActionKind (ledger) or it proves nothing.");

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
