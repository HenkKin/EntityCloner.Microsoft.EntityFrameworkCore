using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using EntityCloner.Microsoft.EntityFrameworkCore.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace EntityCloner.Microsoft.EntityFrameworkCore
{
    public static class DbContextExtensions
    {
        #region Cloning
        public static async Task<IList<TEntity>> CloneAsync<TEntity>(this DbContext source, IQueryable<TEntity> queryable, CloneOptions options = default)
            where TEntity : class
        {
            var entities = await queryable.AsNoTracking().ToListAsync();

            var clonedEntities = source.InternalCloneCollection(new CloneContext(options), typeof(TEntity), null, null, entities);

            return clonedEntities.Cast<TEntity>().ToList();
        }

        public static async Task<TEntity> CloneAsync<TEntity>(this DbContext source, TEntity entityOrListOfEntities, CloneOptions options = default)
            where TEntity : class
        {
            IReadOnlyEntityType entityType;
            if ((typeof(TEntity).IsGenericType && typeof(TEntity).GetGenericTypeDefinition() == typeof(IEnumerable<>)) ||
                (typeof(TEntity).GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))))
            {
                var entityClrType = (typeof(TEntity).HasElementType ? typeof(TEntity).GetElementType() : typeof(TEntity).GenericTypeArguments[0]) ?? typeof(TEntity);

                entityType = source.FindCurrentEntityType(entityClrType, null, null);
                if (entityType == null)
                {
                    throw new ArgumentException("Argument should be a known entity of the DbContext", nameof(entityOrListOfEntities));
                }

                var clonedEntities = source.InternalCloneCollection(new CloneContext(options), entityClrType, null, null, (IEnumerable)entityOrListOfEntities);

                return (TEntity)clonedEntities;
            }

            entityType = source.FindCurrentEntityType(typeof(TEntity), null, null);

            if (entityType == null)
            {
                throw new ArgumentException("Argument should be a known entity of the DbContext", nameof(entityOrListOfEntities));
            }

            var clonedEntity = (TEntity)source.InternalClone(entityOrListOfEntities, null, null, new CloneContext(options));

            return await Task.FromResult(clonedEntity);
        }

        public static Task<TEntity> CloneAsync<TEntity>(this DbContext source, params object[] primaryKey)
            where TEntity : class
        {
            return CloneAsync<TEntity>(source, new CloneOptions(), primaryKey);
        }

        public static Task<TEntity> CloneAsync<TEntity>(this DbContext source, CloneOptions options, params object[] primaryKey)
            where TEntity : class
        {
            return CloneAsync<TEntity>(source, includeQuery => includeQuery, options ?? new CloneOptions(), primaryKey);
        }

        public static Task<TEntity>  CloneAsync<TEntity>(this DbContext source, Func<IClonableQueryable<TEntity>, IClonableQueryable<TEntity>> includeQuery, params object[] primaryKey)
            where TEntity : class
        {
            return CloneAsync(source, includeQuery, new CloneOptions(), primaryKey);
        }

        public static async Task<TEntity> CloneAsync<TEntity>(this DbContext source, Func<IClonableQueryable<TEntity>, IClonableQueryable<TEntity>> includeQuery, CloneOptions options, params object[] primaryKey)
            where TEntity : class
        {
            var entityType = source.FindCurrentEntityType(typeof(TEntity), null, null);
            var primaryKeyProperties = entityType?.FindPrimaryKey()?.Properties.Select(p => p.PropertyInfo).ToList();
            if (primaryKeyProperties == null)
            {
                throw new NotSupportedException("CloneAsync only can handle types with PrimaryKey configuration'");
            }

            var primaryKeyExpression = CreatePrimaryKeyExpression<TEntity>(primaryKey, primaryKeyProperties);

            var query = source.Set<TEntity>().AsNoTracking().Where(primaryKeyExpression);

            var clonableQueryable = new ClonableQueryable<TEntity>(query);

            clonableQueryable = (ClonableQueryable<TEntity>)includeQuery(clonableQueryable);

            var entity = await clonableQueryable.Queryable.SingleAsync();

            // Use the passed options (previously a new CloneOptions() was used here, so the passed options were ignored)
            var clonedEntity = (TEntity)source.InternalClone(entity, null, null, new CloneContext(options));

            return clonedEntity;
        }

        private static object InternalClone(this DbContext source, object entity, string definingNavigationName, IReadOnlyEntityType definingEntityType, CloneContext context)
        {
            // This source instance has already been handled (cycles via inverse navigations): return its clone.
            if (context.ClonesBySourceInstance.TryGetValue(entity, out var cloneOfInstance))
            {
                return cloneOfInstance;
            }

            if (context.Options.PreservePrimaryKeyIdentity)
            {
                var primaryKey = source.CreatePrimaryKey(entity);
                if (primaryKey != null && context.ClonesByPrimaryKey.TryGetValue(primaryKey, out var earlierClonedEntity))
                {
                    // Same entity (by primary key) loaded as another instance, e.g. via another include path.
                    // Reuse the earlier clone and add the navigations that were only loaded on this instance.
                    context.ClonesBySourceInstance.Add(entity, earlierClonedEntity);
                    source.MergeNavigationProperties(entity, definingNavigationName, definingEntityType, earlierClonedEntity, context);
                    return earlierClonedEntity;
                }

                var clonedEntityWithKey = source.CreateShallowClone(entity, context);
                context.ClonesBySourceInstance.Add(entity, clonedEntityWithKey);
                if (primaryKey != null)
                {
                    context.ClonesByPrimaryKey.Add(primaryKey, clonedEntityWithKey);
                }

                source.ResetEntityProperties(entity, definingNavigationName, definingEntityType, clonedEntityWithKey);
                source.ResetNavigationProperties(entity, definingNavigationName, definingEntityType, clonedEntityWithKey, context);
                return clonedEntityWithKey;
            }

            var clonedEntity = source.CreateShallowClone(entity, context);
            context.ClonesBySourceInstance.Add(entity, clonedEntity);

            source.ResetEntityProperties(entity, definingNavigationName, definingEntityType, clonedEntity);
            source.ResetNavigationProperties(entity, definingNavigationName, definingEntityType, clonedEntity, context);

            return clonedEntity;
        }

        /// <summary>
        /// Clones only the entity itself (scalar, complex and unmapped properties) via a json roundtrip.
        /// EF Core navigations are excluded from serialization: they are cloned one by one by <see cref="ResetNavigationProperties"/>.
        /// Without this exclusion every entity was serialized together with the complete graph reachable via its
        /// (inverse) navigations, which made cloning O(n^2) in the number of entities.
        /// Unmapped properties that reference entities (directly or as a collection) are excluded as well, so they are empty on the clone;
        /// unmapped scalar properties are still copied.
        /// </summary>
        private static object CreateShallowClone(this DbContext source, object entity, CloneContext context)
        {
            var serializers = ModelSerializers.For(source.Model);
            var entityClrType = entity.GetType();

            if (context.Options.SerializationMethod == SerializationMethods.SystemTextJson)
            {
                string jsonString = System.Text.Json.JsonSerializer.Serialize(entity, entityClrType, serializers.SystemTextJsonOptions);
                return System.Text.Json.JsonSerializer.Deserialize(jsonString, entityClrType, serializers.SystemTextJsonOptions);
            }
            else // Default SerializationMethods.NewtonsoftJson
            {
                string jsonString = Newtonsoft.Json.JsonConvert.SerializeObject(entity, serializers.NewtonsoftJsonSettings);
                return Newtonsoft.Json.JsonConvert.DeserializeObject(jsonString, entityClrType, serializers.NewtonsoftJsonSettings);
            }
        }

        private static IEnumerable InternalCloneCollection(this DbContext source, CloneContext context, Type collectionItemType, string definingNavigationName, IReadOnlyEntityType definingEntityType, IEnumerable collectionValue)
        {
            // https://learn.microsoft.com/en-us/ef/core/modeling/relationships/navigations#collection-types
            // The underlying collection instance must be implement ICollection<T>, and must have a working Add method. It is common to use List<T> or HashSet<T>
            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(collectionItemType));
            if (list == null)
            {
                throw new ArgumentNullException(nameof(collectionItemType));
            }
            foreach (var item in collectionValue)
            {
                var clonedItemValue = source.InternalClone(item, definingNavigationName, definingEntityType, context);
                list.Add(clonedItemValue);
            }

            return (IEnumerable)ConvertToCollectionType(collectionValue.GetType(), collectionItemType, list);
        }

        private sealed class CloneContext
        {
            public CloneContext(CloneOptions options)
            {
                Options = options ?? new CloneOptions();
            }

            public CloneOptions Options { get; }

            /// <summary>Source instance => cloned instance (reference equality).</summary>
            public Dictionary<object, object> ClonesBySourceInstance { get; } = new Dictionary<object, object>(ReferenceEqualityComparer.Instance);

            /// <summary>Primary key => cloned instance, only used when <see cref="CloneOptions.PreservePrimaryKeyIdentity"/> is enabled.</summary>
            public Dictionary<PrimaryKey, object> ClonesByPrimaryKey { get; } = new Dictionary<PrimaryKey, object>();
        }

        #endregion

        #region Serializers

        /// <summary>
        /// Serializer settings per EF Core model, cached because building them (and the serializers' contract/metadata caches) is expensive.
        /// </summary>
        private sealed class ModelSerializers
        {
            private static readonly ConditionalWeakTable<IModel, ModelSerializers> Cache = new ConditionalWeakTable<IModel, ModelSerializers>();

            public static ModelSerializers For(IModel model) => Cache.GetValue(model, m => new ModelSerializers(m));

            private readonly IReadOnlyDictionary<Type, HashSet<string>> _navigationNamesByClrType;
            private readonly HashSet<Type> _entityClrTypes;

            public Newtonsoft.Json.JsonSerializerSettings NewtonsoftJsonSettings { get; }
            public System.Text.Json.JsonSerializerOptions SystemTextJsonOptions { get; }

            private ModelSerializers(IModel model)
            {
                _navigationNamesByClrType = model.GetEntityTypes()
                    .GroupBy(entityType => entityType.ClrType)
                    .ToDictionary(
                        group => group.Key,
                        group => new HashSet<string>(group.SelectMany(entityType =>
                            entityType.GetNavigations().Select(n => n.Name)
                                .Concat(entityType.GetSkipNavigations().Select(n => n.Name)))));

                _entityClrTypes = new HashSet<Type>(model.GetEntityTypes()
                    .Where(entityType => !entityType.HasSharedClrType)
                    .Select(entityType => entityType.ClrType));

                NewtonsoftJsonSettings = new Newtonsoft.Json.JsonSerializerSettings
                {
                    PreserveReferencesHandling = Newtonsoft.Json.PreserveReferencesHandling.All,
                    TypeNameHandling = Newtonsoft.Json.TypeNameHandling.Auto,
                    ReferenceLoopHandling = Newtonsoft.Json.ReferenceLoopHandling.Ignore,
                    ContractResolver = new IgnoreNavigationsContractResolver(IsExcludedFromShallowClone)
                };

                var typeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver();
                typeInfoResolver.Modifiers.Add(typeInfo =>
                {
                    if (typeInfo.Kind != System.Text.Json.Serialization.Metadata.JsonTypeInfoKind.Object)
                    {
                        return;
                    }

                    for (int i = typeInfo.Properties.Count - 1; i >= 0; i--)
                    {
                        var jsonPropertyInfo = typeInfo.Properties[i];
                        if (jsonPropertyInfo.AttributeProvider is MemberInfo memberInfo && IsExcludedFromShallowClone(typeInfo.Type, memberInfo.Name, jsonPropertyInfo.PropertyType))
                        {
                            typeInfo.Properties.RemoveAt(i);
                        }
                    }
                });

                SystemTextJsonOptions = new System.Text.Json.JsonSerializerOptions
                {
                    ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.Preserve,
                    TypeInfoResolver = typeInfoResolver
                };
            }

            /// <summary>
            /// Navigations are cloned separately. Unmapped properties (e.g. [NotMapped] or Ignore) referring to entities
            /// are left empty: they are not persisted and would otherwise be cloned without their own navigations.
            /// </summary>
            private bool IsExcludedFromShallowClone(Type clrType, string propertyName, Type propertyType)
            {
                return IsNavigation(clrType, propertyName) || IsEntityReference(propertyType);
            }

            private bool IsEntityReference(Type propertyType)
            {
                if (propertyType == null || propertyType == typeof(string))
                {
                    return false;
                }

                if (IsEntityClrType(propertyType))
                {
                    return true;
                }

                var elementType = propertyType.IsArray
                    ? propertyType.GetElementType()
                    : (propertyType.IsGenericType && propertyType.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                        ? propertyType
                        : propertyType.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>)))
                        ?.GenericTypeArguments[0];

                return elementType != null && IsEntityClrType(elementType);
            }

            private bool IsEntityClrType(Type type)
            {
                for (var current = type; current != null && current != typeof(object); current = current.BaseType)
                {
                    if (_entityClrTypes.Contains(current))
                    {
                        return true;
                    }
                }

                return false;
            }

            private bool IsNavigation(Type clrType, string propertyName)
            {
                // Walk the type hierarchy: navigations can be declared on a (mapped) base type.
                for (var type = clrType; type != null && type != typeof(object); type = type.BaseType)
                {
                    if (_navigationNamesByClrType.TryGetValue(type, out var navigationNames) && navigationNames.Contains(propertyName))
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        private sealed class IgnoreNavigationsContractResolver : Newtonsoft.Json.Serialization.DefaultContractResolver
        {
            private readonly Func<Type, string, Type, bool> _isNavigation;

            public IgnoreNavigationsContractResolver(Func<Type, string, Type, bool> isNavigation)
            {
                _isNavigation = isNavigation;
            }

            protected override IList<Newtonsoft.Json.Serialization.JsonProperty> CreateProperties(Type type, Newtonsoft.Json.MemberSerialization memberSerialization)
            {
                return base.CreateProperties(type, memberSerialization)
                    .Where(property => !_isNavigation(type, property.UnderlyingName, property.PropertyType))
                    .ToList();
            }
        }

        #endregion

        #region Helpers
        private static IReadOnlyEntityType FindCurrentEntityType(this DbContext source, Type entityClrType, string definingNavigationName, IReadOnlyEntityType definingEntityType)
        {
            if (!string.IsNullOrEmpty(definingNavigationName) && definingEntityType != null)
            {
                var entity = source.Model.FindEntityType(entityClrType, definingNavigationName, definingEntityType);
                if (entity != null)
                {
                    return entity;
                }
            }
            return source.Model.FindEntityType(entityClrType);
        }

        /// <summary>
        /// Returns the primary key of the entity, or null when the entity type has no primary key (e.g. owned types without own key).
        /// </summary>
        private static PrimaryKey CreatePrimaryKey(this DbContext source, object entity)
        {
            var entityType = source.FindCurrentEntityType(entity.GetType(), null, null);
            var primaryKeyProperties = entityType?.FindPrimaryKey()?.Properties.Select(p => p.PropertyInfo).ToList();
            if (primaryKeyProperties == null || primaryKeyProperties.Any(p => p == null))
            {
                return null;
            }

            var values = new object[primaryKeyProperties.Count];
            for (int i = 0; i < primaryKeyProperties.Count; i++)
            {
                var primaryKeyProperty = primaryKeyProperties[i];
                var idPart = primaryKeyProperty.GetValue(entity);

                if (idPart?.GetType() != primaryKeyProperty.PropertyType)
                {
                    throw new NotSupportedException(
                        $"CreatePrimaryKey only can handle id of type '{primaryKeyProperty.PropertyType.FullName}', passed id of type '{idPart?.GetType().FullName}'");
                }

                values[i] = idPart;
            }

            return new PrimaryKey(entityType.Name, values);
        }

        private sealed class PrimaryKey : IEquatable<PrimaryKey>
        {
            private readonly string _entityTypeName;
            private readonly object[] _values;

            public PrimaryKey(string entityTypeName, object[] values)
            {
                _entityTypeName = entityTypeName;
                _values = values;
            }

            public bool Equals(PrimaryKey other)
            {
                return other != null
                    && _entityTypeName == other._entityTypeName
                    && StructuralComparisons.StructuralEqualityComparer.Equals(_values, other._values);
            }

            public override bool Equals(object obj) => Equals(obj as PrimaryKey);

            public override int GetHashCode()
                => HashCode.Combine(_entityTypeName, StructuralComparisons.StructuralEqualityComparer.GetHashCode(_values));
        }

        private static object ConvertToCollectionType(Type collectionType, Type entityType, ICollection collectionValue)
        {
            if (collectionType.IsInterface)
            {
                var list = Activator.CreateInstance(typeof(List<>).MakeGenericType(entityType), collectionValue);
                return list;
            }

            if (collectionType.IsArray)
            {
                var array = Array.CreateInstance(entityType, collectionValue.Count);
                var index = 0;
                foreach (var item in collectionValue)
                {
                    array.SetValue(item, index);
                    index++;
                }

                return array;
            }

            return Activator.CreateInstance(collectionType, collectionValue);
        }

        private static Expression<Func<TEntity, bool>> CreatePrimaryKeyExpression<TEntity>(object[] primaryKey, List<PropertyInfo> primaryKeyProperties)
            where TEntity : class
        {
            Expression<Func<TEntity, bool>> primaryKeyExpression = e => true;

            for (int i = 0; i < primaryKeyProperties.Count; i++)
            {
                var primaryKeyProperty = primaryKeyProperties[i];
                var idPart = primaryKey[i];

                if (idPart?.GetType() != primaryKeyProperty.PropertyType)
                {
                    throw new NotSupportedException(
                        $"CloneAsync only can handle id of type '{primaryKeyProperty.PropertyType.FullName}', passed id of type '{idPart?.GetType().FullName}'");
                }

                var idPartPredicate = BuildPredicate<TEntity>(primaryKeyProperty.Name, ExpressionType.Equal, idPart);
                primaryKeyExpression = primaryKeyExpression.AndAlso(idPartPredicate);
            }

            return primaryKeyExpression;
        }

        private static Expression<Func<T, bool>> BuildPredicate<T>(string propertyName, ExpressionType comparison, object value)
        {
            var parameter = Expression.Parameter(typeof(T), "x");
            var left = propertyName.Split('.').Aggregate((Expression)parameter, Expression.Property);

            // Create a strongly-typed closure to  force EF Core to create a parameter
            var wrapperType = typeof(Wrapper<>).MakeGenericType(left.Type);
            var wrapper = Activator.CreateInstance(wrapperType, value);

            var wrapperExpression = Expression.Constant(wrapper);
            var valueExpression = Expression.Property(wrapperExpression, "PkValue");

            var body = Expression.MakeBinary(comparison, left, valueExpression);

            return Expression.Lambda<Func<T, bool>>(body, parameter);
        }

        private class Wrapper<TValue>
        {
            public TValue PkValue { get; }
            public Wrapper(TValue pkValue) => PkValue = pkValue;
        }

        public static Expression<Func<T, bool>> AndAlso<T>(this Expression<Func<T, bool>> expr1, Expression<Func<T, bool>> expr2)
        {
            var parameter = expr1.Parameters[0];

            // Rebind expr2's parameter naar expr1's parameter
            var visitor = new ReplaceParameterVisitor(expr2.Parameters[0], parameter);
            var body2 = visitor.Visit(expr2.Body);

            var body = Expression.AndAlso(expr1.Body, body2);

            return Expression.Lambda<Func<T, bool>>(body, parameter);
        }

        private class ReplaceParameterVisitor : ExpressionVisitor
        {
            private readonly ParameterExpression _oldParam;
            private readonly ParameterExpression _newParam;

            public ReplaceParameterVisitor(ParameterExpression oldParam, ParameterExpression newParam)
            {
                _oldParam = oldParam;
                _newParam = newParam;
            }

            protected override Expression VisitParameter(ParameterExpression node)
                => node == _oldParam ? _newParam : base.VisitParameter(node);
        }

        #endregion

        #region Reset Properties

        private static void ResetNavigationProperties(this DbContext source, object entity, string definingNavigationName, IReadOnlyEntityType definingEntityType, object clonedEntity, CloneContext context)
        {
            var entityType = source.FindCurrentEntityType(entity.GetType(), definingNavigationName, definingEntityType);
            if (entityType != null)
            {
                foreach (var navigation in entityType.GetNavigations())
                {
                    ResetNavigationProperty(source, entity, clonedEntity, navigation, context);
                }

                foreach (var navigation in entityType.GetSkipNavigations())
                {
                    ResetSkipNavigationProperty(source, entity, clonedEntity, navigation, context);
                }
            }
        }

        private static void ResetNavigationProperty<TNavigation>(DbContext source, object entity, object clonedEntity, TNavigation navigation, CloneContext context)
            where TNavigation : IReadOnlyNavigation
        {
            var navigationValue = GetNavigationValue(navigation, entity);
            if (navigationValue != null)
            {
                if (navigation.IsOnDependent)
                {
                    foreach (var foreignKeyProperty in navigation.ForeignKey.Properties)
                    {
                        ResetProperty(foreignKeyProperty, clonedEntity);
                    }
                }

                if (navigation.IsCollection)
                {
                    var collection = source.InternalCloneCollection(context, navigation.ClrType.GenericTypeArguments[0], navigation.Name, navigation.DeclaringEntityType, (IEnumerable)navigationValue);
                    SetNavigationValue(navigation, clonedEntity, collection);

                    if (!navigation.IsOnDependent)
                    {
                        foreach (var clonedDependent in (IEnumerable)collection)
                        {
                            ResetForeignKeyProperties(navigation.ForeignKey, clonedDependent);
                        }
                    }
                }
                else
                {
                    var clonedPropertyValue = source.InternalClone(navigationValue, navigation.Name, navigation.DeclaringEntityType, context);
                    SetNavigationValue(navigation, clonedEntity, clonedPropertyValue);

                    if (!navigation.IsOnDependent)
                    {
                        ResetForeignKeyProperties(navigation.ForeignKey, clonedPropertyValue);
                    }
                }
            }
            else
            {
                ResetNullNavigationProperty(navigation, clonedEntity);
            }
        }

        /// <summary>
        /// The foreign key of a cloned dependent still refers to the source principal. When the relationship has no inverse navigation
        /// on the dependent, it is not reset while cloning the dependent itself, so reset it from the principal side.
        /// </summary>
        private static void ResetForeignKeyProperties(IReadOnlyForeignKey foreignKey, object clonedDependent)
        {
            if (clonedDependent == null)
            {
                return;
            }

            foreach (var foreignKeyProperty in foreignKey.Properties)
            {
                ResetProperty(foreignKeyProperty, clonedDependent);
            }
        }

        /// <summary>
        /// Navigations are excluded
        /// would remain on the clone. Keep the clone in line with the source, where the navigation is null.
        /// </summary>
        private static void ResetNullNavigationProperty(IReadOnlyPropertyBase navigation, object clonedEntity)
        {
            if (GetNavigationValue(navigation, clonedEntity) != null)
            {
                SetNavigationValue(navigation, clonedEntity, null);
            }
        }

        /// <summary>
        /// Reads the navigation via its property, or via its backing field when there is no property (field-only navigation).
        /// </summary>
        private static object GetNavigationValue(IReadOnlyPropertyBase navigation, object entity)
        {
            if (navigation.PropertyInfo?.GetMethod != null)
            {
                return navigation.PropertyInfo.GetValue(entity);
            }

            return navigation.FieldInfo?.GetValue(entity);
        }

        /// <summary>
        /// Writes the navigation via its backing field (like EF Core does by default), or via the property setter when there is no backing field.
        /// Navigations without backing field and without setter (e.g. computed properties) are skipped.
        /// </summary>
        private static void SetNavigationValue(IReadOnlyPropertyBase navigation, object entity, object value)
        {
            if (navigation.FieldInfo != null)
            {
                navigation.FieldInfo.SetValue(entity, value);
            }
            else if (navigation.PropertyInfo?.SetMethod != null)
            {
                navigation.PropertyInfo.SetValue(entity, value);
            }
        }

        private static void ResetSkipNavigationProperty<TNavigation>(DbContext source, object entity, object clonedEntity, TNavigation navigation, CloneContext context)
            where TNavigation : IReadOnlySkipNavigation
        {
            var navigationValue = GetNavigationValue(navigation, entity);
            if (navigationValue != null)
            {
                if (navigation.ForeignKey != null && navigation.IsOnDependent)
                {
                    foreach (var foreignKeyProperty in navigation.ForeignKey.Properties)
                    {
                        ResetProperty(foreignKeyProperty, clonedEntity);
                    }
                }

                if (navigation.IsCollection)
                {
                    var collection = source.InternalCloneCollection(context, navigation.ClrType.GenericTypeArguments[0], navigation.Name, navigation.DeclaringEntityType, (IEnumerable)navigationValue);
                    SetNavigationValue(navigation, clonedEntity, collection);
                }
                else
                {
                    var clonedPropertyValue = source.InternalClone(navigationValue, navigation.Name, navigation.DeclaringEntityType, context);
                    SetNavigationValue(navigation, clonedEntity, clonedPropertyValue);
                }
            }
            else
            {
                ResetNullNavigationProperty(navigation, clonedEntity);
            }
        }

        private static void ResetEntityProperties(this DbContext source, object entity, string definingNavigationName, IReadOnlyEntityType definingEntityType, object clonedEntity)
        {
            foreach (var property in source.FindCurrentEntityType(entity.GetType(), definingNavigationName, definingEntityType).GetProperties())
            {
                if (property.IsConcurrencyToken)
                {
                    ResetProperty(property, clonedEntity);
                }

                if (property.IsPrimaryKey())
                {
                    ResetProperty(property, clonedEntity);
                }
            }
        }

        private static void ResetProperty(IReadOnlyProperty property, object entity)
        {
            if (property.PropertyInfo == null)
            {
                return;
            }

            property.PropertyInfo.SetValue(entity, property.IsNullable ? null : GetDefault(property.ClrType));
        }

        private static object GetDefault(Type type)
        {
            if (type.IsValueType)
            {
                return Activator.CreateInstance(type);
            }
            return null;
        }

        #endregion

        #region Merge properties

        /// <summary>
        /// PreservePrimaryKeyIdentity: the same entity was loaded more than once (e.g. via different include paths).
        /// Navigations that are loaded on this instance, but not (yet) on the earlier clone, are cloned and added to the earlier clone.
        /// Navigations that are loaded on both are visited as well, so deeper includes on this instance are merged too,
        /// and collection items that are only loaded on this instance are added to the collection of the earlier clone.
        /// </summary>
        private static void MergeNavigationProperties(this DbContext source, object entity, string definingNavigationName, IReadOnlyEntityType definingEntityType, object earlierClonedEntity, CloneContext context)
        {
            var entityType = source.FindCurrentEntityType(entity.GetType(), definingNavigationName, definingEntityType);
            if (entityType == null)
            {
                return;
            }

            foreach (var navigation in entityType.GetNavigations())
            {
                MergeNavigationProperty(source, entity, earlierClonedEntity, navigation, navigation.IsCollection, navigation.Name, navigation.DeclaringEntityType, context,
                    () => ResetNavigationProperty(source, entity, earlierClonedEntity, navigation, context));
            }

            foreach (var navigation in entityType.GetSkipNavigations())
            {
                MergeNavigationProperty(source, entity, earlierClonedEntity, navigation, navigation.IsCollection, navigation.Name, navigation.DeclaringEntityType, context,
                    () => ResetSkipNavigationProperty(source, entity, earlierClonedEntity, navigation, context));
            }
        }

        private static void MergeNavigationProperty(DbContext source, object entity, object earlierClonedEntity, IReadOnlyPropertyBase navigation, bool isCollection, string navigationName, IReadOnlyEntityType declaringEntityType, CloneContext context, Action cloneNavigationIntoEarlierClone)
        {
            var navigationValue = GetNavigationValue(navigation, entity);
            if (navigationValue == null)
            {
                return;
            }

            var earlierNavigationValue = GetNavigationValue(navigation, earlierClonedEntity);
            var earlierHasNoValue = earlierNavigationValue == null ||
                                    (isCollection && !((IEnumerable)earlierNavigationValue).Cast<object>().Any());

            if (earlierHasNoValue)
            {
                cloneNavigationIntoEarlierClone();
                return;
            }

            // Both loaded: visit the related entities, so navigations included deeper on this instance are merged as well.
            if (isCollection)
            {
                // The collections can contain different items, e.g. when the same entity is loaded via
                // include paths with different filters (filtered include). Add the items that are missing.
                var missingClonedItems = new List<object>();
                foreach (var item in (IEnumerable)navigationValue)
                {
                    var clonedItem = source.InternalClone(item, navigationName, declaringEntityType, context);

                    // Reference check: entities may override Equals, but we need to know whether this exact clone is present.
                    if (!((IEnumerable)earlierNavigationValue).Cast<object>().Any(existing => ReferenceEquals(existing, clonedItem)) &&
                        !missingClonedItems.Any(missing => ReferenceEquals(missing, clonedItem)))
                    {
                        missingClonedItems.Add(clonedItem);
                    }
                }

                if (missingClonedItems.Count > 0)
                {
                    AddToCollection(navigation, earlierClonedEntity, earlierNavigationValue, missingClonedItems);
                }
            }
            else
            {
                source.InternalClone(navigationValue, navigationName, declaringEntityType, context);
            }
        }

        private static void AddToCollection(IReadOnlyPropertyBase navigation, object entity, object collection, List<object> itemsToAdd)
        {
            var collectionItemType = navigation.ClrType.IsArray
                ? navigation.ClrType.GetElementType()
                : navigation.ClrType.GenericTypeArguments[0];

            // Mutable non-generic list (List<T>, Collection<T>, ...)
            if (collection is IList list && !list.IsReadOnly && !list.IsFixedSize)
            {
                foreach (var item in itemsToAdd)
                {
                    list.Add(item);
                }
                return;
            }

            // Mutable generic collection (HashSet<T>, ...)
            var genericCollectionType = typeof(ICollection<>).MakeGenericType(collectionItemType);
            if (genericCollectionType.IsInstanceOfType(collection) &&
                !(bool)genericCollectionType.GetProperty(nameof(ICollection<object>.IsReadOnly)).GetValue(collection))
            {
                var addMethod = genericCollectionType.GetMethod(nameof(ICollection<object>.Add));
                foreach (var item in itemsToAdd)
                {
                    addMethod.Invoke(collection, new[] { item });
                }
                return;
            }

            // Fixed size or read-only (e.g. arrays): replace with a new collection of the same type containing all items.
            var allItems = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(collectionItemType));
            foreach (var item in ((IEnumerable)collection).Cast<object>().Concat(itemsToAdd))
            {
                allItems.Add(item);
            }
            SetNavigationValue(navigation, entity, ConvertToCollectionType(collection.GetType(), collectionItemType, allItems));
        }

        #endregion
    }
}
