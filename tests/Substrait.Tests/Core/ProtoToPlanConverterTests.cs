// Copyright (c) Microsoft Corporation
// SPDX-License-Identifier: Apache-2.0

using Google.Protobuf;
using Substrait.Core.Expression;
using Substrait.Core.Expression.Converters;
using Substrait.Core.Extension;
using Substrait.Core.Extension.Functions;
using Substrait.Core.Extension.Types;
using Substrait.Core.Plan;
using Substrait.Core.Plan.Converters;
using Substrait.Core.Relation;
using Substrait.Core.Type;
using Substrait.Core.Type.Converters;
using Substrait.Protobuf;
using Substrait.Tools;
using ProtoExecutionBehavior = Substrait.Protobuf.ExecutionBehavior;
using ProtoPlan = Substrait.Protobuf.Plan;
using ProtoRel = Substrait.Protobuf.Rel;
using ProtoVersion = Substrait.Protobuf.Version;

namespace Substrait.Tests.Core;

public sealed class ProtoToPlanConverterTests
{
    private static readonly string[] ExpectedRootNames = ["output"];
    private readonly ProtoToPlanConverter converter = new(new ExtensionsCollection());

    [Test]
    public async Task ConvertsRootNamesAndVersion()
    {
        ProtoPlan plan = CreatePlan();

        IPlan result = this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF);

        await Assert.That(result.Roots.Count).IsEqualTo(1);
        await Assert.That(result.Roots[0].Input).IsAssignableTo<NamedTableRead>();
        await Assert.That(result.Roots[0].Names.ToArray()).IsEquivalentTo(ExpectedRootNames, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(result.Version.MajorNumber).IsEqualTo(1U);
        await Assert.That(result.Version.MinorNumber).IsEqualTo(2U);
        await Assert.That(result.Version.PatchNumber).IsEqualTo(3U);
        await Assert.That(result.Version.GitHash).IsEqualTo("abc");
        await Assert.That(result.Version.Producer).IsEqualTo("tests");
    }

    [Test]
    public async Task ConvertsMultiplePlanRoots()
    {
        ProtoPlan plan = CreatePlan();
        plan.Relations.Add(CreatePlan().Relations[0]);

        IPlan result = this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF);

        await Assert.That(result.Relations.Count).IsEqualTo(2);
        await Assert.That(result.Roots.Count).IsEqualTo(2);
        await Assert.That(result.Roots[1]).IsEqualTo(result.Roots[0]);
        await Assert.That(this.converter.From(new PlanToProtoConverter().From(result), ExtensionsDictionary.StrictMode.OFF)).IsEqualTo(result);
    }

    [Test]
    public async Task ConvertsNonRootPlanRelation()
    {
        ProtoPlan plan = CreatePlan();
        plan.Relations[0] = new PlanRel { Rel = CreateRead() };

        IPlan result = this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF);

        await Assert.That(result.Relations.Count).IsEqualTo(1);
        await Assert.That(result.Roots.Count).IsEqualTo(0);
        await Assert.That(result.Relations[0].Input).IsAssignableTo<NamedTableRead>();
        await Assert.That(this.converter.From(new PlanToProtoConverter().From(result), ExtensionsDictionary.StrictMode.OFF)).IsEqualTo(result);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RejectsNamedLambdasAcrossImportEntryPoints(bool nonRoot)
    {
        ProtoPlan plan = CreatePlan();
        PlanRel entry = nonRoot ? new PlanRel { Rel = CreateRead() } : CreatePlan().Relations[0];
        plan.Relations.Add(entry);
        var expression = new Substrait.Protobuf.Expression { Literal = new() { I64 = 1 } };
        plan.NamedLambdas.Add(new NamedLambda
        {
            LambdaAnchor = 1,
            Lambda = new()
            {
                Parameters = new() { Nullability = Substrait.Protobuf.Type.Types.Nullability.Required },
                Body = expression,
            },
        });

        byte[] bytes = plan.ToByteArray();
        string json = JsonFormatter.Default.Format(plan);
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, bytes);
            foreach (var mode in new[] { ExtensionsDictionary.StrictMode.STRICT, ExtensionsDictionary.StrictMode.OFF })
            {
                using MemoryStream stream = new(bytes);
                Func<IPlan>[] imports =
                [
                    () => this.converter.From(plan, mode),
                    () => this.converter.FromBytes(bytes, mode),
                    () => this.converter.FromStream(stream, mode),
                    () => this.converter.FromFile(path, mode),
                    () => this.converter.FromJson(json, mode),
                ];
                foreach (var import in imports)
                {
                    NotSupportedException error = await Assert.That(import).ThrowsExactly<NotSupportedException>().And.IsNotNull();
                    await Assert.That(error.Message).Contains("named_lambdas");
                }

                await Assert.That(stream.CanRead).IsTrue();
            }

            await Assert.That(plan.ToByteArray().SequenceEqual(bytes)).IsTrue();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task RoundTripsTypeAliases()
    {
        ProtoPlan plan = CreatePlanWithAliasedRead();
        plan.TypeAliases.Add(new Substrait.Protobuf.TypeAlias { TypeAliasAnchor = 7, Type = RequiredI64() });

        IPlan result = this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF);

        await Assert.That(result.Metadata.TypeAliases.Definitions[7]).IsEqualTo(TypeFactory.REQUIRED.I64);
        await Assert.That(((NamedTableRead)result.Roots[0].Input).RecordType.Fields[0]).IsEqualTo(new ParameterizedType.AliasReference(7, IType.NullableType.Required));

        ProtoPlan serialized = new PlanToProtoConverter().From(result);
        await Assert.That(serialized.TypeAliases.Single().TypeAliasAnchor).IsEqualTo(7U);
        await Assert.That(serialized.TypeAliases.Single().Type).IsEqualTo(RequiredI64());
        await Assert.That(this.converter.From(serialized, ExtensionsDictionary.StrictMode.OFF)).IsEqualTo(result);
    }

    [Test]
    public async Task RejectsTypeAliasReferenceWithoutAlias()
    {
        ProtoPlan plan = CreatePlanWithAliasedRead();
        plan.TypeAliases.Add(new Substrait.Protobuf.TypeAlias { TypeAliasAnchor = 8, Type = RequiredI64() });

        ArgumentException error = await Assert.That(() => this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF))
            .ThrowsExactly<ArgumentException>().And.IsNotNull();
        await Assert.That(error.Message).Contains("Invalid type alias ID: 7");
    }

    [Test]
    public async Task RejectsNestedTypeAliasReferenceWithoutAliasWithItsPath()
    {
        ProtoPlan plan = CreatePlan();
        plan.Relations[0].Root.Input.Read.BaseSchema.Struct.Types_[0] = new Substrait.Protobuf.Type
        {
            List = new Substrait.Protobuf.Type.Types.List
            {
                Type = new Substrait.Protobuf.Type
                {
                    Alias = new Substrait.Protobuf.Type.Types.TypeAliasReference
                    {
                        TypeAliasReference_ = 7,
                        Nullability = Substrait.Protobuf.Type.Types.Nullability.Required,
                    },
                },
                Nullability = Substrait.Protobuf.Type.Types.Nullability.Required,
            },
        };

        System.Runtime.Serialization.SerializationException error = await Assert.That(() => this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF))
            .ThrowsExactly<System.Runtime.Serialization.SerializationException>().And.IsNotNull();
        await Assert.That(error.Message).Contains("Invalid type alias ID: 7");
        await Assert.That(error.Message).Contains("list element");
    }

    [Test]
    public async Task RejectsUserDefinedLiteralTypeAliasWithoutAlias()
    {
        ProtoPlan plan = CreatePlan();
        plan.Relations[0].Root.Input = new ProtoRel
        {
            Project = new ProjectRel
            {
                Input = CreateRead(),
                Expressions =
                {
                    new Protobuf.Expression
                    {
                        Literal = new()
                        {
                            UserDefined = new() { TypeAliasReference = 9, Value = Google.Protobuf.WellKnownTypes.Any.Pack(new Google.Protobuf.WellKnownTypes.StringValue { Value = "x" }) },
                        },
                    },
                },
                Common = new RelCommon(),
            },
        };

        ArgumentException error = await Assert.That(() => this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF))
            .ThrowsExactly<ArgumentException>().And.IsNotNull();
        await Assert.That(error.Message).Contains("Invalid type alias ID: 9");

        plan.TypeAliases.Add(new Substrait.Protobuf.TypeAlias { TypeAliasAnchor = 9, Type = RequiredI64() });
        IPlan result = this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF);
        await Assert.That(this.converter.From(new PlanToProtoConverter().From(result), ExtensionsDictionary.StrictMode.OFF)).IsEqualTo(result);
    }

    [Test]
    public async Task TypeAliasesParticipateInMetadataEquality()
    {
        ProtoPlan first = CreatePlanWithAliasedRead();
        first.TypeAliases.Add(new Substrait.Protobuf.TypeAlias { TypeAliasAnchor = 7, Type = RequiredI64() });
        ProtoPlan second = first.Clone();
        second.TypeAliases[0].Type = new Substrait.Protobuf.Type { I32 = new() { Nullability = Substrait.Protobuf.Type.Types.Nullability.Required } };

        IPlan firstPlan = this.converter.From(first, ExtensionsDictionary.StrictMode.OFF);
        IPlan secondPlan = this.converter.From(second, ExtensionsDictionary.StrictMode.OFF);

        await Assert.That(firstPlan.Metadata).IsNotEqualTo(secondPlan.Metadata);
        await Assert.That(firstPlan.Metadata).IsEqualTo(this.converter.From(first.Clone(), ExtensionsDictionary.StrictMode.OFF).Metadata);
        await Assert.That(firstPlan.Metadata.GetHashCode()).IsEqualTo(this.converter.From(first.Clone(), ExtensionsDictionary.StrictMode.OFF).Metadata.GetHashCode());
    }

    [Test]
    [Arguments(ProtoExecutionBehavior.Types.VariableEvaluationMode.Unspecified, VariableEvaluationMode.Unspecified)]
    [Arguments(ProtoExecutionBehavior.Types.VariableEvaluationMode.PerPlan, VariableEvaluationMode.PerPlan)]
    [Arguments(ProtoExecutionBehavior.Types.VariableEvaluationMode.PerRecord, VariableEvaluationMode.PerRecord)]
    public async Task RoundTripsExecutionBehavior(ProtoExecutionBehavior.Types.VariableEvaluationMode protoMode, VariableEvaluationMode mode)
    {
        ProtoPlan plan = CreatePlan();
        plan.ExecutionBehavior.VariableEvalMode = protoMode;

        IPlan result = this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF);

        await Assert.That(result.ExecutionBehavior.VariableEvaluationMode).IsEqualTo(mode);
        await Assert.That(new PlanToProtoConverter().From(result).ExecutionBehavior.VariableEvalMode).IsEqualTo(protoMode);
    }

    [Test]
    public async Task RejectsPlanWithoutExecutionBehavior()
    {
        ProtoPlan plan = CreatePlan();
        plan.ExecutionBehavior = null;

        System.Runtime.Serialization.SerializationException error = await Assert.That(() => this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF))
            .ThrowsExactly<System.Runtime.Serialization.SerializationException>().And.IsNotNull();
        await Assert.That(error.Message).Contains("execution behavior");
    }

    [Test]
    public async Task ExecutionBehaviorParticipatesInPlanEquality()
    {
        ProtoPlan perRecord = CreatePlan();
        perRecord.ExecutionBehavior.VariableEvalMode = ProtoExecutionBehavior.Types.VariableEvaluationMode.PerRecord;

        IPlan perPlanResult = this.converter.From(CreatePlan(), ExtensionsDictionary.StrictMode.OFF);
        IPlan perRecordResult = this.converter.From(perRecord, ExtensionsDictionary.StrictMode.OFF);

        await Assert.That(perRecordResult).IsNotEqualTo(perPlanResult);
        await Assert.That(perPlanResult.GetHashCode()).IsEqualTo(this.converter.From(CreatePlan(), ExtensionsDictionary.StrictMode.OFF).GetHashCode());
    }

    [Test]
    public async Task RoundTripsParameterBindings()
    {
        ProtoPlan plan = CreatePlan();
        plan.ParameterBindings.Add(new DynamicParameterBinding { ParameterAnchor = 3, Value = new() { I64 = 5 } });
        plan.ParameterBindings.Add(new DynamicParameterBinding { ParameterAnchor = 0, Value = new() { String = "x", Nullable = true } });

        IPlan result = this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF);

        await Assert.That(result.Metadata.ParameterBindings.Count).IsEqualTo(2);
        await Assert.That(result.Metadata.ParameterBindings[0].ParameterAnchor).IsEqualTo(3U);
        await Assert.That(result.Metadata.ParameterBindings[0].Value).IsEqualTo(new Literal.I64Literal(5));
        await Assert.That(result.Metadata.ParameterBindings[1].ParameterAnchor).IsEqualTo(0U);
        await Assert.That(result.Metadata.ParameterBindings[1].Value).IsEqualTo(new Literal.StrLiteral("x", IType.NullableType.Nullable));

        ProtoPlan serialized = new PlanToProtoConverter().From(result);
        await Assert.That(serialized.ParameterBindings).IsEquivalentTo(plan.ParameterBindings, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(this.converter.From(serialized, ExtensionsDictionary.StrictMode.OFF)).IsEqualTo(result);
        await Assert.That(new PlanToProtoConverter().From(result, maxInlineRelExpressionDepth: 8).ParameterBindings)
            .IsEquivalentTo(plan.ParameterBindings, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task RejectsDuplicateParameterBindingAnchors()
    {
        ProtoPlan plan = CreatePlan();
        plan.ParameterBindings.Add(new DynamicParameterBinding { ParameterAnchor = 3, Value = new() { I64 = 5 } });
        plan.ParameterBindings.Add(new DynamicParameterBinding { ParameterAnchor = 3, Value = new() { I64 = 6 } });

        await Assert.That(() => this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF))
            .ThrowsExactly<System.Runtime.Serialization.SerializationException>();
    }

    [Test]
    public async Task RejectsParameterBindingWithoutValue()
    {
        ProtoPlan plan = CreatePlan();
        plan.ParameterBindings.Add(new DynamicParameterBinding { ParameterAnchor = 3 });

        await Assert.That(() => this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF))
            .ThrowsExactly<System.Runtime.Serialization.SerializationException>();
    }

    [Test]
    public async Task ParameterBindingCollectionsCompareElementTypesThroughAliases()
    {
        ProtoPlan plan = CreatePlan();
        plan.TypeAliases.Add(new Substrait.Protobuf.TypeAlias { TypeAliasAnchor = 7, Type = RequiredI64() });
        plan.ParameterBindings.Add(new DynamicParameterBinding { ParameterAnchor = 3, Value = ListWithNullOfAlias7() });
        plan.ParameterBindings.Add(new DynamicParameterBinding
        {
            ParameterAnchor = 4,
            Value = new Protobuf.Expression.Types.Literal
            {
                Map = new Protobuf.Expression.Types.Literal.Types.Map
                {
                    KeyValues =
                    {
                        new Protobuf.Expression.Types.Literal.Types.Map.Types.KeyValue { Key = new() { String = "a" }, Value = new() { I64 = 5, Nullable = true } },
                        new Protobuf.Expression.Types.Literal.Types.Map.Types.KeyValue { Key = new() { String = "b" }, Value = NullOfAlias7() },
                    },
                },
            },
        });

        IPlan result = this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF);

        ProtoPlan serialized = new PlanToProtoConverter().From(result);
        await Assert.That(serialized.ParameterBindings[0].Value.List.Values[1].Null.Alias.TypeAliasReference_).IsEqualTo(7U);
        await Assert.That(serialized.ParameterBindings[1].Value.Map.KeyValues[1].Value.Null.Alias.TypeAliasReference_).IsEqualTo(7U);
        await Assert.That(this.converter.From(serialized, ExtensionsDictionary.StrictMode.OFF)).IsEqualTo(result);
    }

    [Test]
    public async Task RelationListLiteralComparesElementTypesThroughAliases()
    {
        ProtoPlan plan = CreatePlan();
        plan.TypeAliases.Add(new Substrait.Protobuf.TypeAlias { TypeAliasAnchor = 7, Type = RequiredI64() });
        plan.Relations[0].Root.Input = new ProtoRel
        {
            Project = new ProjectRel
            {
                Input = CreateRead(),
                Expressions = { new Protobuf.Expression { Literal = ListWithNullOfAlias7() } },
                Common = new RelCommon(),
            },
        };

        IPlan result = this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF);

        ProtoPlan serialized = new PlanToProtoConverter().From(result);
        await Assert.That(serialized.Relations[0].Root.Input.Project.Expressions[0].Literal.List.Values[1].Null.Alias.TypeAliasReference_).IsEqualTo(7U);
        await Assert.That(this.converter.From(serialized, ExtensionsDictionary.StrictMode.OFF)).IsEqualTo(result);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task PlanExportRevalidatesCollectionsAgainstDestinationAliases(bool useMap, bool inRelation)
    {
        // The collection sits either in a parameter binding or in a relation expression, never both.
        Protobuf.Expression.Types.Literal collection = useMap ? MapWithNullOfAlias7() : ListWithNullOfAlias7();
        ProtoPlan plan = CreatePlan();
        plan.TypeAliases.Add(new Substrait.Protobuf.TypeAlias { TypeAliasAnchor = 7, Type = RequiredI64() });
        if (inRelation)
        {
            plan.Relations[0].Root.Input = new ProtoRel
            {
                Project = new ProjectRel
                {
                    Input = CreateRead(),
                    Expressions = { new Protobuf.Expression { Literal = collection } },
                    Common = new RelCommon(),
                },
            };
        }
        else
        {
            plan.ParameterBindings.Add(new DynamicParameterBinding { ParameterAnchor = 3, Value = collection });
        }

        IPlan imported = this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF);
        await Assert.That(imported.Metadata.ParameterBindings.Count).IsEqualTo(inRelation ? 0 : 1);

        PlanToProtoConverter exporter = new();
        Substrait.Core.Plan.Plan equivalent = ReplaceAliases(imported, TypeFactory.REQUIRED.I64);
        await Assert.That(this.converter.From(exporter.From(equivalent), ExtensionsDictionary.StrictMode.OFF)).IsEqualTo(equivalent);

        await Assert.That(() => exporter.From(ReplaceAliases(imported, TypeFactory.REQUIRED.I32))).ThrowsExactly<ArgumentException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StandaloneExpressionExportKeepsAliasReferences(bool useMap)
    {
        ProtoPlan plan = CreatePlan();
        plan.TypeAliases.Add(new Substrait.Protobuf.TypeAlias { TypeAliasAnchor = 7, Type = RequiredI64() });
        plan.ParameterBindings.Add(new DynamicParameterBinding { ParameterAnchor = 3, Value = useMap ? MapWithNullOfAlias7() : ListWithNullOfAlias7() });

        IPlan imported = this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF);
        Protobuf.Expression.Types.Literal exported = new ExpressionToProtoConverter(new TypeToProtoConverter()).From(imported.Metadata.ParameterBindings[0].Value).Literal;

        Protobuf.Expression.Types.Literal nullElement = useMap ? exported.Map.KeyValues[1].Value : exported.List.Values[1];
        await Assert.That(nullElement.Null.Alias.TypeAliasReference_).IsEqualTo(7U);
    }

    [Test]
    public async Task DeeplyNestedCollectionElementsCompareThroughAliases()
    {
        static Protobuf.Expression.Types.Literal Chain(Protobuf.Expression.Types.Literal literal)
        {
            for (int depth = 0; depth < 20000; depth++)
            {
                literal = new() { List = new() { Values = { literal } } };
            }

            return literal;
        }

        ProtoPlan plan = CreatePlan();
        plan.TypeAliases.Add(new Substrait.Protobuf.TypeAlias { TypeAliasAnchor = 7, Type = RequiredI64() });
        plan.ParameterBindings.Add(new DynamicParameterBinding
        {
            ParameterAnchor = 3,
            Value = new() { List = new() { Values = { Chain(new() { I64 = 5, Nullable = true }), Chain(NullOfAlias7()) } } },
        });

        IPlan result = this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF);

        await Assert.That(this.converter.From(new PlanToProtoConverter().From(result), ExtensionsDictionary.StrictMode.OFF)).IsEqualTo(result);
    }

    [Test]
    public async Task CollectionElementsResolveAliasesNestedInCompositeTypes()
    {
        static Protobuf.Expression.Types.Literal Wrap(Protobuf.Expression.Types.Literal element) => new() { List = new() { Values = { element } } };

        static ProtoPlan Plan(Substrait.Protobuf.Type definition, Protobuf.Expression.Types.Literal first, Protobuf.Expression.Types.Literal second)
        {
            ProtoPlan plan = CreatePlan();
            plan.TypeAliases.Add(new Substrait.Protobuf.TypeAlias { TypeAliasAnchor = 7, Type = definition });
            plan.ParameterBindings.Add(new DynamicParameterBinding { ParameterAnchor = 3, Value = new() { List = new() { Values = { Wrap(first), Wrap(second) } } } });
            return plan;
        }

        Protobuf.Expression.Types.Literal nullableI64 = new() { I64 = 5, Nullable = true };
        Substrait.Protobuf.Type i32 = new() { I32 = new() { Nullability = Substrait.Protobuf.Type.Types.Nullability.Required } };

        IPlan result = this.converter.From(Plan(RequiredI64(), NullOfAlias7(), nullableI64), ExtensionsDictionary.StrictMode.OFF);
        await Assert.That(this.converter.From(new PlanToProtoConverter().From(result), ExtensionsDictionary.StrictMode.OFF)).IsEqualTo(result);
        await Assert.That(() => this.converter.From(Plan(i32, NullOfAlias7(), nullableI64), ExtensionsDictionary.StrictMode.OFF))
            .ThrowsExactly<System.Runtime.Serialization.SerializationException>();
    }

    [Test]
    public async Task NestedCollectionElementsCompareLiteralVariations()
    {
        static ProtoPlan Plan(Protobuf.Expression.Types.Literal first, Protobuf.Expression.Types.Literal second)
        {
            ProtoPlan plan = PlanWithVariedUserDefinedBinding(first, second);
            plan.ParameterBindings[0].Value = new()
            {
                List = new()
                {
                    Values =
                    {
                        new Protobuf.Expression.Types.Literal { List = new() { Values = { first } } },
                        new Protobuf.Expression.Types.Literal { List = new() { Values = { second } } },
                    },
                },
            };
            return plan;
        }

        await Assert.That(() => this.converter.From(Plan(UserDefinedAlias(5, 9), UserDefinedAlias(5, 10)), ExtensionsDictionary.StrictMode.OFF))
            .ThrowsExactly<System.Runtime.Serialization.SerializationException>();
        await Assert.That(() => this.converter.From(Plan(UserDefinedAlias(5, 9), UserDefinedDirect(10)), ExtensionsDictionary.StrictMode.OFF))
            .ThrowsExactly<System.Runtime.Serialization.SerializationException>();

        IPlan result = this.converter.From(Plan(UserDefinedAlias(5, 9), UserDefinedDirect(9)), ExtensionsDictionary.StrictMode.OFF);
        await Assert.That(this.converter.From(new PlanToProtoConverter().From(result), ExtensionsDictionary.StrictMode.OFF)).IsEqualTo(result);
    }

    [Test]
    public async Task CollectionElementsCompareLiteralVariationsAfterAliasResolution()
    {
        await Assert.That(() => this.converter.From(PlanWithVariedUserDefinedBinding(UserDefinedAlias(5, 9), UserDefinedAlias(5, 10)), ExtensionsDictionary.StrictMode.OFF))
            .ThrowsExactly<System.Runtime.Serialization.SerializationException>();
        await Assert.That(() => this.converter.From(PlanWithVariedUserDefinedBinding(UserDefinedAlias(5, 9), UserDefinedDirect(10)), ExtensionsDictionary.StrictMode.OFF))
            .ThrowsExactly<System.Runtime.Serialization.SerializationException>();

        ProtoPlan mixed = PlanWithVariedUserDefinedBinding(UserDefinedAlias(5, 9), UserDefinedDirect(9));
        IPlan result = this.converter.From(mixed, ExtensionsDictionary.StrictMode.OFF);
        ProtoPlan serialized = new PlanToProtoConverter().From(result);
        List<Protobuf.Expression.Types.Literal> values = serialized.ParameterBindings[0].Value.List.Values.ToList();
        await Assert.That(values[0].UserDefined.TypeAliasReference).IsEqualTo(5U);
        await Assert.That(values[1].UserDefined.TypeReference).IsEqualTo(7U);
        await Assert.That(this.converter.From(serialized, ExtensionsDictionary.StrictMode.OFF)).IsEqualTo(result);
    }

    [Test]
    public async Task NestedSingletonListsImportWithoutAliasResolution()
    {
        Protobuf.Expression.Types.Literal literal = new() { I64 = 1 };
        for (int depth = 0; depth < 200; depth++)
        {
            literal = new() { List = new() { Values = { literal } } };
        }

        ProtoPlan plan = CreatePlan();
        plan.ParameterBindings.Add(new DynamicParameterBinding { ParameterAnchor = 3, Value = literal });

        IPlan result = this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF);

        await Assert.That(this.converter.From(new PlanToProtoConverter().From(result), ExtensionsDictionary.StrictMode.OFF)).IsEqualTo(result);
    }

    [Test]
    public async Task ParameterBindingListRejectsElementTypesThatDifferThroughAliases()
    {
        ProtoPlan plan = CreatePlan();
        plan.TypeAliases.Add(new Substrait.Protobuf.TypeAlias
        {
            TypeAliasAnchor = 7,
            Type = new Substrait.Protobuf.Type { I32 = new() { Nullability = Substrait.Protobuf.Type.Types.Nullability.Required } },
        });
        plan.ParameterBindings.Add(new DynamicParameterBinding { ParameterAnchor = 3, Value = ListWithNullOfAlias7() });

        await Assert.That(() => this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF))
            .ThrowsExactly<System.Runtime.Serialization.SerializationException>();
    }

    [Test]
    public async Task RoundTripsPlanSemantics()
    {
        IPlan original = this.converter.From(CreatePlan(), ExtensionsDictionary.StrictMode.OFF);

        ProtoPlan serialized = new PlanToProtoConverter().From(original);
        IPlan roundTripped = this.converter.From(serialized, ExtensionsDictionary.StrictMode.OFF);

        await Assert.That(roundTripped).IsEqualTo(original);
    }

    [Test]
    public async Task RoundTripsStandardFunctionUrns()
    {
        const string urn = "extension:io.substrait:functions_arithmetic";
        var read = new NamedTableRead(
            new Substrait.Core.Type.NamedStruct(["value"], TypeFactory.REQUIRED.Struct([TypeFactory.REQUIRED.I64])),
            ["orders"],
            null);
        var function = new Substrait.Core.Expression.Expression.ScalarFunctionInvocation(
            urn, "add:i64_i64", [new Literal.I64Literal(1), new Literal.I64Literal(2)], TypeFactory.REQUIRED.I64, null);
        IPlan plan = new Substrait.Core.Plan.Plan(
            [new Substrait.Core.Plan.Plan.Root(new Project(read, [function]), ["value", "sum"])],
            Substrait.Core.Plan.Version.Current,
            TestPlans.PerPlan);

        ProtoPlan serialized = new PlanToProtoConverter().From(plan);
        await Assert.That(serialized.ExtensionUrns.Single().Urn).IsEqualTo(urn);
        await Assert.That(serialized.Extensions[0].ExtensionFunction.ExtensionUrnReference).IsEqualTo(serialized.ExtensionUrns[0].ExtensionUrnAnchor);

        ProtoPlan[] roundTrips =
        [
            ProtoPlan.Parser.ParseFrom(serialized.ToByteArray()),
            JsonParser.Default.Parse<ProtoPlan>(JsonFormatter.Default.Format(serialized)),
        ];
        foreach (ProtoPlan roundTrip in roundTrips)
        {
            IPlan converted = new ProtoToPlanConverter().From(roundTrip);
            var invocation = (Substrait.Core.Expression.Expression.ScalarFunctionInvocation)((Project)converted.Roots[0].Input).Expressions[0];
            await Assert.That(invocation.Declaration).IsNotNull();
            await Assert.That(invocation.Declaration.Uri).IsEqualTo(urn);
            await Assert.That(new PlanToProtoConverter().From(converted)).IsEqualTo(serialized);
        }
    }

    [Test]
    public async Task NumbersFunctionAndTypeVariationAnchorsIndependently()
    {
        var variation = new TypeVariationImpl("extension:example:types", "i64", "custom", string.Empty, FunctionBehavior.INHERITS);
        var schema = new Substrait.Core.Type.NamedStruct(
            ["value"],
            TypeFactory.REQUIRED.Struct([TypeFactory.REQUIRED.I64_(variation)]));
        var read = new NamedTableRead(schema, ["orders"], null);
        var function = new Substrait.Core.Expression.Expression.ScalarFunctionInvocation(
            "extension:example:functions",
            "identity:i64",
            [new Literal.I64Literal(1)],
            TypeFactory.REQUIRED.I64,
            null);
        var project = new Project(read, [function]);
        IPlan plan = new Substrait.Core.Plan.Plan(
            [new Substrait.Core.Plan.Plan.Root(project, ["value", "result"])],
            Substrait.Core.Plan.Version.Current,
            TestPlans.PerPlan);

        ProtoPlan result = new PlanToProtoConverter().From(plan);

        await Assert.That(result.Relations[0].Root.Input.Project.Input.Read.BaseSchema.Struct.Types_[0].I64.TypeVariationReference).IsEqualTo(1U);
        await Assert.That(result.Relations[0].Root.Input.Project.Expressions[0].ScalarFunction.FunctionReference).IsEqualTo(0U);
        await Assert.That(result.Extensions.Single(extension => extension.ExtensionTypeVariation is not null).ExtensionTypeVariation.TypeVariationAnchor).IsEqualTo(1U);
        await Assert.That(result.Extensions.Single(extension => extension.ExtensionFunction is not null).ExtensionFunction.FunctionAnchor).IsEqualTo(0U);
    }

    [Test]
    public async Task ExportsExtensionDeclarationsUsedByTypeAliases()
    {
        var variation = new TypeVariationImpl("extension:example:types", "i64", "custom", string.Empty, FunctionBehavior.INHERITS);
        TypeAliasTable aliases = new TypeAliasTable.Builder().Add(7, TypeFactory.REQUIRED.I64_(variation)).Build();
        var read = new NamedTableRead(
            new Substrait.Core.Type.NamedStruct(["value"], TypeFactory.REQUIRED.Struct([TypeFactory.REQUIRED.I64])), ["orders"], null);
        IPlan plan = new Substrait.Core.Plan.Plan(
            new Substrait.Core.Metadata.PlanMetadata(null, null, null, null, aliases, null),
            [new Substrait.Core.Plan.Plan.Root(read, ["value"])],
            Substrait.Core.Plan.Version.Current,
            TestPlans.PerPlan);

        ProtoPlan result = new PlanToProtoConverter().From(plan);

        uint anchor = result.TypeAliases.Single().Type.I64.TypeVariationReference;
        await Assert.That(result.Extensions.Single().ExtensionTypeVariation.TypeVariationAnchor).IsEqualTo(anchor);
    }

    [Test]
    public async Task ExportRejectsTypeAliasReferencesWithoutAlias()
    {
        var read = new NamedTableRead(
            new Substrait.Core.Type.NamedStruct(["value"], TypeFactory.REQUIRED.Struct([TypeFactory.REQUIRED.AliasReference(7)])), ["orders"], null);
        var plainRead = new NamedTableRead(
            new Substrait.Core.Type.NamedStruct(["value"], TypeFactory.REQUIRED.Struct([TypeFactory.REQUIRED.I64])), ["orders"], null);
        var literal = new Literal.UserDefinedLiteral(9, new Google.Protobuf.WellKnownTypes.StringValue { Value = "x" });
        TypeAliasTable aliases = new TypeAliasTable.Builder().Add(7, TypeFactory.REQUIRED.I64).Add(9, TypeFactory.REQUIRED.I64).Build();
        (IRel Input, string[] Names, uint Anchor)[] cases = [(read, ["value"], 7), (new Project(plainRead, [literal]), ["value", "literal"], 9)];
        foreach ((IRel input, string[] names, uint anchor) in cases)
        {
            ArgumentException error = await Assert.That(() => new PlanToProtoConverter().From(CreateCorePlan(input, names, TypeAliasTable.Empty)))
                .ThrowsExactly<ArgumentException>().And.IsNotNull();
            await Assert.That(error.Message).Contains($"Invalid type alias ID: {anchor}");

            IPlan declared = CreateCorePlan(input, names, aliases);
            await Assert.That(this.converter.From(new PlanToProtoConverter().From(declared), ExtensionsDictionary.StrictMode.OFF)).IsEqualTo(declared);
        }
    }

    [Test]
    public async Task ResolvesExtendedExpressionUrns()
    {
        ExtendedExpression expression = new()
        {
            ExtensionUrns = { new SimpleExtensionURN { ExtensionUrnAnchor = 1, Urn = "extension:example:functions" } },
            Extensions =
            {
                new SimpleExtensionDeclaration
                {
                    ExtensionFunction = new() { ExtensionUrnReference = 1, FunctionAnchor = 7, Name = "identity:i64" },
                },
            },
        };

        FunctionImplAnchor anchor = new ExtensionsDictionary.Builder(expression).Build().GetFunctionAnchor(7);

        await Assert.That(anchor.Namespace).IsEqualTo("extension:example:functions");
        await Assert.That(anchor.Key).IsEqualTo("identity:i64");
    }

    [Test]
    public async Task ConvertedPlanRoundTripsDeterministicallyThroughBinaryAndJson()
    {
        IPlan original = this.converter.From(CreatePlan(), ExtensionsDictionary.StrictMode.OFF);
        PlanToProtoConverter serializer = new();
        ProtoPlan serialized = serializer.From(original);
        string directory = Path.Combine(Path.GetTempPath(), nameof(ProtoToPlanConverterTests), Guid.NewGuid().ToString("N"));
        string binaryPath = Path.Combine(directory, "plan.pb");
        string jsonPath = Path.Combine(directory, "plan.json");

        try
        {
            FileUtils.WritePlan(serialized, binaryPath, FileUtils.FileType.Protobuf);
            FileUtils.WritePlan(serialized, jsonPath, FileUtils.FileType.Json);

            await Assert.That(File.ReadAllBytes(binaryPath)).IsEquivalentTo(serialized.ToByteArray(), TUnit.Assertions.Enums.CollectionOrdering.Matching);
            await Assert.That(serializer.From(original).ToByteArray()).IsEquivalentTo(serialized.ToByteArray(), TUnit.Assertions.Enums.CollectionOrdering.Matching);
            await Assert.That(this.converter.From(FileUtils.FetchPlan(binaryPath, FileUtils.FileType.Protobuf), ExtensionsDictionary.StrictMode.OFF)).IsEqualTo(original);
            await Assert.That(this.converter.From(FileUtils.FetchPlan(jsonPath, FileUtils.FileType.Json), ExtensionsDictionary.StrictMode.OFF)).IsEqualTo(original);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Test]
    public async Task FunctionResolutionHonorsStrictMode()
    {
        ProtoPlan plan = CreatePlanWithExtensions(
            new SimpleExtensionDeclaration
            {
                ExtensionFunction = new()
                {
                    ExtensionUrnReference = 1,
                    FunctionAnchor = 0,
                    Name = "missing:i64",
                },
            });
        plan.Relations[0].Root.Input = new ProtoRel
        {
            Project = new ProjectRel
            {
                Input = CreateRead(),
                Expressions =
                {
                    new Protobuf.Expression
                    {
                        ScalarFunction = new Protobuf.Expression.Types.ScalarFunction
                        {
                            FunctionReference = 0,
                            OutputType = RequiredI64(),
                        },
                    },
                },
                Common = new RelCommon(),
            },
        };

        IPlan nonStrict = this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF);

        await Assert.That(((Substrait.Core.Expression.Expression.ScalarFunctionInvocation)((Project)nonStrict.Roots[0].Input).Expressions[0]).Declaration).IsNull();
        await Assert.That(() => this.converter.From(plan, ExtensionsDictionary.StrictMode.FUNCTION)).ThrowsExactly<ArgumentException>();
    }

    [Test]
    public async Task TypeVariationResolutionHonorsStrictMode()
    {
        ProtoPlan plan = CreatePlanWithExtensions(
            new SimpleExtensionDeclaration
            {
                ExtensionTypeVariation = new()
                {
                    ExtensionUrnReference = 1,
                    TypeVariationAnchor = 1,
                    Name = "missing",
                },
            });
        plan.Relations[0].Root.Input.Read.BaseSchema.Struct.Types_[0].I64.TypeVariationReference = 1;

        IPlan nonStrict = this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF);

        ITypeVariation? variation = ((NamedTableRead)nonStrict.Roots[0].Input).RecordType.Fields[0].TypeVariation;
        await Assert.That(variation?.Namespace).IsEqualTo("extension:example:missing");
        await Assert.That(variation?.Name).IsEqualTo("missing");
        await Assert.That(() => this.converter.From(plan, ExtensionsDictionary.StrictMode.TYPE_VARIATION)).ThrowsExactly<ArgumentException>();
    }

    [Test]
    public async Task PreservesUnresolvedTypeVariationReferencesInNonStrictMode()
    {
        ProtoPlan plan = CreatePlanWithExtensions(
            new SimpleExtensionDeclaration
            {
                ExtensionTypeVariation = new()
                {
                    ExtensionUrnReference = 1,
                    TypeVariationAnchor = 7,
                    Name = "missing",
                },
            });
        Substrait.Protobuf.Type aliased = RequiredI64();
        aliased.I64.TypeVariationReference = 7;
        plan.TypeAliases.Add(new Substrait.Protobuf.TypeAlias { TypeAliasAnchor = 3, Type = aliased });
        plan.ParameterBindings.Add(new DynamicParameterBinding { ParameterAnchor = 0, Value = new() { I64 = 5, TypeVariationReference = 7 } });
        plan.Relations[0].Root.Input.Read.BaseSchema.Struct.Types_[0].I64.TypeVariationReference = 7;

        IPlan result = this.converter.From(plan, ExtensionsDictionary.StrictMode.OFF);
        ProtoPlan serialized = new PlanToProtoConverter().From(result);

        uint anchor = serialized.Extensions.Single().ExtensionTypeVariation.TypeVariationAnchor;
        await Assert.That(anchor).IsNotEqualTo(0U);
        await Assert.That(serialized.TypeAliases.Single().Type.I64.TypeVariationReference).IsEqualTo(anchor);
        await Assert.That(serialized.ParameterBindings.Single().Value.TypeVariationReference).IsEqualTo(anchor);
        await Assert.That(serialized.Relations[0].Root.Input.Read.BaseSchema.Struct.Types_[0].I64.TypeVariationReference).IsEqualTo(anchor);
        await Assert.That(this.converter.From(serialized, ExtensionsDictionary.StrictMode.OFF)).IsEqualTo(result);
    }

    private static Substrait.Core.Plan.Plan CreateCorePlan(IRel input, IEnumerable<string> names, TypeAliasTable aliases) =>
        new Substrait.Core.Plan.Plan(
            new Substrait.Core.Metadata.PlanMetadata(null, null, null, null, aliases, null),
            [new Substrait.Core.Plan.Plan.Root(input, names)],
            Substrait.Core.Plan.Version.Current,
            TestPlans.PerPlan);

    private static Substrait.Core.Plan.Plan ReplaceAliases(IPlan plan, IType definition) => Substrait.Core.Plan.Plan.FromRelations(
        new(null, null, null, null, new TypeAliasTable.Builder().Add(7, definition).Build(), plan.Metadata.ParameterBindings),
        plan.Relations,
        plan.Version,
        plan.ExecutionBehavior);

    private static Protobuf.Expression.Types.Literal UserDefinedAlias(uint alias, uint variation) => new()
    {
        TypeVariationReference = variation,
        UserDefined = new() { TypeAliasReference = alias, Value = Google.Protobuf.WellKnownTypes.Any.Pack(new Google.Protobuf.WellKnownTypes.StringValue { Value = "x" }) },
    };

    private static Protobuf.Expression.Types.Literal UserDefinedDirect(uint variation) => new()
    {
        TypeVariationReference = variation,
        UserDefined = new() { TypeReference = 7, Value = Google.Protobuf.WellKnownTypes.Any.Pack(new Google.Protobuf.WellKnownTypes.StringValue { Value = "x" }) },
    };

    private static ProtoPlan PlanWithVariedUserDefinedBinding(Protobuf.Expression.Types.Literal first, Protobuf.Expression.Types.Literal second)
    {
        ProtoPlan plan = CreatePlan();
        plan.ExtensionUrns.Add(new SimpleExtensionURN { ExtensionUrnAnchor = 1, Urn = "extension:test:shapes" });
        plan.Extensions.Add(new SimpleExtensionDeclaration { ExtensionType = new() { ExtensionUrnReference = 1, TypeAnchor = 7, Name = "point" } });
        plan.Extensions.Add(new SimpleExtensionDeclaration { ExtensionTypeVariation = new() { ExtensionUrnReference = 1, TypeVariationAnchor = 9, Name = "small" } });
        plan.Extensions.Add(new SimpleExtensionDeclaration { ExtensionTypeVariation = new() { ExtensionUrnReference = 1, TypeVariationAnchor = 10, Name = "sparse" } });
        plan.TypeAliases.Add(new Substrait.Protobuf.TypeAlias
        {
            TypeAliasAnchor = 5,
            Type = new Substrait.Protobuf.Type { UserDefined = new() { TypeReference = 7, Nullability = Substrait.Protobuf.Type.Types.Nullability.Required } },
        });
        plan.ParameterBindings.Add(new DynamicParameterBinding
        {
            ParameterAnchor = 3,
            Value = new Protobuf.Expression.Types.Literal { List = new() { Values = { first, second } } },
        });
        return plan;
    }

    private static ProtoPlan CreatePlan()
    {
        return new ProtoPlan
        {
            Version = new ProtoVersion
            {
                MajorNumber = 1,
                MinorNumber = 2,
                PatchNumber = 3,
                GitHash = "abc",
                Producer = "tests",
            },
            ExecutionBehavior = new ProtoExecutionBehavior { VariableEvalMode = ProtoExecutionBehavior.Types.VariableEvaluationMode.PerPlan },
            Relations =
            {
                new PlanRel
                {
                    Root = new RelRoot
                    {
                        Input = CreateRead(),
                        Names = { "output" },
                    },
                },
            },
        };
    }

    private static ProtoPlan CreatePlanWithAliasedRead()
    {
        ProtoPlan plan = CreatePlan();
        plan.Relations[0].Root.Input.Read.BaseSchema.Struct.Types_[0] = new Substrait.Protobuf.Type
        {
            Alias = new Substrait.Protobuf.Type.Types.TypeAliasReference
            {
                TypeAliasReference_ = 7,
                Nullability = Substrait.Protobuf.Type.Types.Nullability.Required,
            },
        };
        return plan;
    }

    private static ProtoPlan CreatePlanWithExtensions(SimpleExtensionDeclaration extension)
    {
        ProtoPlan plan = CreatePlan();
        plan.ExtensionUrns.Add(new SimpleExtensionURN { ExtensionUrnAnchor = 1, Urn = "extension:example:missing" });
        plan.Extensions.Add(extension);
        return plan;
    }

    private static Protobuf.Expression.Types.Literal NullOfAlias7() => new()
    {
        Null = new Substrait.Protobuf.Type
        {
            Alias = new Substrait.Protobuf.Type.Types.TypeAliasReference
            {
                TypeAliasReference_ = 7,
                Nullability = Substrait.Protobuf.Type.Types.Nullability.Nullable,
            },
        },
    };

    private static Protobuf.Expression.Types.Literal ListWithNullOfAlias7()
    {
        var list = new Protobuf.Expression.Types.Literal.Types.List();
        list.Values.Add(new Protobuf.Expression.Types.Literal { I64 = 5, Nullable = true });
        list.Values.Add(NullOfAlias7());
        return new Protobuf.Expression.Types.Literal { List = list };
    }

    private static Protobuf.Expression.Types.Literal MapWithNullOfAlias7()
    {
        var map = new Protobuf.Expression.Types.Literal.Types.Map();
        map.KeyValues.Add(new Protobuf.Expression.Types.Literal.Types.Map.Types.KeyValue { Key = new() { String = "a" }, Value = new() { I64 = 5, Nullable = true } });
        map.KeyValues.Add(new Protobuf.Expression.Types.Literal.Types.Map.Types.KeyValue { Key = new() { String = "b" }, Value = NullOfAlias7() });
        return new Protobuf.Expression.Types.Literal { Map = map };
    }

    private static Substrait.Protobuf.Type RequiredI64()
    {
        return new Substrait.Protobuf.Type
        {
            I64 = new Substrait.Protobuf.Type.Types.I64
            {
                Nullability = Substrait.Protobuf.Type.Types.Nullability.Required,
            },
        };
    }

    private static ProtoRel CreateRead()
    {
        return new ProtoRel
        {
            Read = new ReadRel
            {
                BaseSchema = new Substrait.Protobuf.NamedStruct
                {
                    Names = { "value" },
                    Struct = new Substrait.Protobuf.Type.Types.Struct
                    {
                        Types_ =
                        {
                            RequiredI64(),
                        },
                        Nullability = Substrait.Protobuf.Type.Types.Nullability.Required,
                    },
                },
                NamedTable = new ReadRel.Types.NamedTable { Names = { "orders" } },
                Common = new RelCommon(),
            },
        };
    }
}
