using SemiStep.Core.Plc.Configuration;
using SemiStep.Core.Plc.S7.Serialization;
using SemiStep.Tests.Helpers;

namespace SemiStep.Tests.S7.Helpers;

/// <summary>Builds an <see cref="ArrayCodec"/> without a registry, at the test registries' WString size.</summary>
internal static class TestArrayCodecFactory
{
	public static ArrayCodec Create(
		PlcConfiguration configuration,
		int wStringMaxChars = TestRecipeMetadataRegistryFactory.DefaultStringMaxLength)
	{
		var layout = configuration.Layout;
		return new ArrayCodec(layout.IntDb, layout.FloatDb, layout.StringDb, wStringMaxChars);
	}
}
