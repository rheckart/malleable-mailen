using YamlDotNet.Serialization;

namespace Mailien.Specs;

[YamlStaticContext]
public partial class WorkspaceSpecYamlContext : StaticContext
{
}

sealed class DynamicWorkspaceSpecYamlContext : StaticContext
{
    readonly StaticContext innerContext;
    readonly YamlDotNet.Serialization.ObjectFactories.StaticObjectFactory factory;
    readonly ITypeResolver resolver;

    public DynamicWorkspaceSpecYamlContext(StaticContext inner)
    {
        innerContext = inner;
        factory = new DynamicCollectionObjectFactory(inner.GetFactory());
        resolver = new DynamicTypeResolver(inner.GetTypeResolver(), IsKnownType);
    }

    public override YamlDotNet.Serialization.ObjectFactories.StaticObjectFactory GetFactory() => factory;

    public override ITypeResolver GetTypeResolver() => resolver;

    public override ITypeInspector GetTypeInspector() => innerContext.GetTypeInspector();

    public override bool IsKnownType(Type type) =>
        type == typeof(List<object>)
        || type == typeof(object[])
        || type == typeof(string[])
        || type == typeof(Dictionary<object, object>)
        || type == typeof(Dictionary<string, object>)
        || innerContext.IsKnownType(type);

    sealed class DynamicCollectionObjectFactory(YamlDotNet.Serialization.ObjectFactories.StaticObjectFactory inner) : YamlDotNet.Serialization.ObjectFactories.StaticObjectFactory
    {
        public override object Create(Type type)
        {
            if (type == typeof(List<object>))
                return new List<object?>();
            if (type == typeof(Dictionary<object, object>))
                return new Dictionary<object, object?>();
            if (type == typeof(Dictionary<string, object>))
                return new Dictionary<string, object?>(StringComparer.Ordinal);
            return inner.Create(type);
        }

        public override Array CreateArray(Type type, int count)
        {
            if (type == typeof(object[]))
                return new object?[count];
            if (type == typeof(string[]))
                return new string[count];
            return inner.CreateArray(type, count);
        }

        public override bool IsDictionary(Type type) =>
            type == typeof(Dictionary<object, object>)
            || type == typeof(Dictionary<string, object>)
            || inner.IsDictionary(type);

        public override bool IsArray(Type type) =>
            type == typeof(object[])
            || type == typeof(string[])
            || inner.IsArray(type);

        public override bool IsList(Type type) =>
            type == typeof(List<object>)
            || inner.IsList(type);

        public override Type GetKeyType(Type type)
        {
            if (type == typeof(Dictionary<object, object>))
                return typeof(object);
            if (type == typeof(Dictionary<string, object>))
                return typeof(string);
            return inner.GetKeyType(type);
        }

        public override Type GetValueType(Type type)
        {
            if (type == typeof(List<object>)
                || type == typeof(object[])
                || type == typeof(Dictionary<object, object>)
                || type == typeof(Dictionary<string, object>))
            {
                return typeof(object);
            }

            if (type == typeof(string[]))
                return typeof(string);

            return inner.GetValueType(type);
        }

        public override void ExecuteOnDeserializing(object value) => inner.ExecuteOnDeserializing(value);

        public override void ExecuteOnDeserialized(object value) => inner.ExecuteOnDeserialized(value);

        public override void ExecuteOnSerializing(object value) => inner.ExecuteOnSerializing(value);

        public override void ExecuteOnSerialized(object value) => inner.ExecuteOnSerialized(value);
    }

    sealed class DynamicTypeResolver(ITypeResolver inner, Func<Type, bool> isKnown) : ITypeResolver
    {
        public Type Resolve(Type staticType, object? actualValue)
        {
            var resolved = inner.Resolve(staticType, actualValue);
            return resolved == staticType && actualValue is not null && isKnown(actualValue.GetType())
                ? actualValue.GetType()
                : resolved;
        }
    }
}
