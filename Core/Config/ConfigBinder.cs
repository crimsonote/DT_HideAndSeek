using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Configuration;

namespace HideAndSeek.Core
{
    /// <summary>
    /// 扫描带 <see cref="PatchFeatureAttribute"/> 的类型，把其中标记了
    /// <see cref="ConfigFieldAttribute"/> 的静态 ConfigEntry 字段自动 Bind 到同一 Section。
    /// Enabled 由 <see cref="Patching.PatchLoader"/> 负责，保证段内顺序：Enabled 在前，子项在后。
    ///
    /// 因此功能代码里不出现 Config.Bind —— 与 DT_Tools 的约定一致。
    /// </summary>
    internal static class ConfigBinder
    {
        private static readonly object BindMethodGate = new object();
        private static readonly Dictionary<Type, MethodInfo> ClosedBindMethods = new Dictionary<Type, MethodInfo>();
        private static MethodInfo _bindDefinition;

        /// <summary>
        /// 取 ConfigFile.Bind&lt;T&gt;(section, key, defaultValue, description) 的闭合方法。
        /// 元数据在进程内不变：四参泛型定义只查一次，闭合结果按值类型缓存，
        /// 避免每个配置字段各扫一遍 GetMethods + First。
        /// </summary>
        private static MethodInfo GetBindMethod(Type valueType)
        {
            lock (BindMethodGate)
            {
                if (ClosedBindMethods.TryGetValue(valueType, out var closed))
                    return closed;

                if (_bindDefinition == null)
                {
                    _bindDefinition = typeof(ConfigFile)
                        .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                        .First(m =>
                            m.Name == nameof(ConfigFile.Bind) &&
                            m.IsGenericMethodDefinition &&
                            m.GetParameters().Length == 4 &&
                            m.GetParameters()[2].ParameterType.IsGenericParameter);
                }

                closed = _bindDefinition.MakeGenericMethod(valueType);
                ClosedBindMethods[valueType] = closed;
                return closed;
            }
        }

        public static void BindFields(ConfigFile config, Type featureType, string section)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (featureType == null) throw new ArgumentNullException(nameof(featureType));
            if (string.IsNullOrEmpty(section)) throw new ArgumentException("section required", nameof(section));

            var fields = featureType
                .GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(f => f.IsStatic && Attribute.IsDefined(f, typeof(ConfigFieldAttribute)))
                .OrderBy(f => f.MetadataToken);   // 源码声明顺序，稳定

            foreach (var field in fields)
            {
                var attr = (ConfigFieldAttribute)Attribute.GetCustomAttribute(field, typeof(ConfigFieldAttribute));
                var entryType = field.FieldType;

                if (!entryType.IsGenericType ||
                    entryType.GetGenericTypeDefinition() != typeof(ConfigEntry<>))
                {
                    throw new InvalidOperationException(
                        $"[ConfigField] {featureType.Name}.{field.Name} 必须是 ConfigEntry<T>，实际为 {entryType.Name}");
                }

                var valueType = entryType.GetGenericArguments()[0];
                string key = string.IsNullOrEmpty(attr.Key) ? field.Name : attr.Key;

                object defaultValue = CoerceDefault(attr.Default, valueType);
                var description = BuildDescription(attr, valueType);

                var genericBind = GetBindMethod(valueType);
                object entry = genericBind.Invoke(config, new object[]
                {
                    section,
                    key,
                    defaultValue,
                    description
                });

                field.SetValue(null, entry);
            }
        }

        private static object CoerceDefault(object value, Type targetType)
        {
            if (value == null)
                return targetType.IsValueType ? Activator.CreateInstance(targetType) : null;

            if (targetType.IsInstanceOfType(value))
                return value;

            try
            {
                if (targetType.IsEnum)
                    return Enum.ToObject(targetType, value);

                return Convert.ChangeType(value, targetType);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"无法将默认值 {value} ({value.GetType().Name}) 转为 {targetType.Name}", ex);
            }
        }

        private static ConfigDescription BuildDescription(ConfigFieldAttribute attr, Type valueType)
        {
            AcceptableValueBase acceptable = null;

            if (attr.HasMin || attr.HasMax)
            {
                if (valueType == typeof(float))
                {
                    float min = attr.HasMin ? attr.Min : float.MinValue;
                    float max = attr.HasMax ? attr.Max : float.MaxValue;
                    acceptable = new AcceptableValueRange<float>(min, max);
                }
                else if (valueType == typeof(int))
                {
                    int min = attr.HasMin ? (int)attr.Min : int.MinValue;
                    int max = attr.HasMax ? (int)attr.Max : int.MaxValue;
                    acceptable = new AcceptableValueRange<int>(min, max);
                }
                else if (valueType == typeof(double))
                {
                    double min = attr.HasMin ? attr.Min : double.MinValue;
                    double max = attr.HasMax ? attr.Max : double.MaxValue;
                    acceptable = new AcceptableValueRange<double>(min, max);
                }
            }

            return new ConfigDescription(attr.Description ?? "", acceptable);
        }
    }
}
