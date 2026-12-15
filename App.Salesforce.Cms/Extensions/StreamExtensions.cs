using Blackbird.Applications.Sdk.Common.Exceptions;
using Blackbird.Filters.Content;
using Blackbird.Filters.Transformations;

namespace Apps.Salesforce.Cms.Extensions;

public static class StreamExtensions
{
    public static (TransformationLoadResult Loaded, CodedContent Content) LoadContent(this Stream file, string fileName)
    {
        var loaded = Transformation.Load(file, fileName);
        if (!loaded.Success)
            throw new PluginMisconfigurationException(loaded.Error);

        var target = loaded.Target();
        return !target.Success ? throw new PluginMisconfigurationException(target.Error) : (loaded, target.Value);
    }
}