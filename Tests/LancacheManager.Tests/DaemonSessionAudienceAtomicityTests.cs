using System.Reflection;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;

namespace LancacheManager.Tests;

public sealed class DaemonSessionAudienceAtomicityTests
{
    [Fact]
    public void DaemonSessionAudience_IsStoredBehindOneReference()
    {
        PropertyInfo? property = typeof(DaemonSession).GetProperty(
            "Audience",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(property);

        FieldInfo[] instanceFields = typeof(DaemonSession).GetFields(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotEmpty(instanceFields);

        Assert.DoesNotContain(
            instanceFields,
            field => (Nullable.GetUnderlyingType(field.FieldType) ?? field.FieldType) == typeof(SessionAudience));

        if (property.PropertyType.IsValueType)
        {
            Assert.Contains(
                instanceFields,
                field => !field.FieldType.IsValueType && HoldsAudience(field.FieldType));
        }

        var session = new DaemonSession();
        var expected = new SessionAudience(
            Guid.NewGuid(),
            MainAdminOnly: true,
            OwnGroup: false,
            UserAccountId: Guid.NewGuid());
        session.Audience = expected;
        Assert.Equal(expected, session.Audience);
        session.Audience = null;
        Assert.Null(session.Audience);
    }

    private static bool HoldsAudience(Type fieldType)
    {
        if (fieldType == typeof(object))
        {
            return true;
        }
        if (fieldType.IsGenericType && fieldType.GetGenericArguments().Contains(typeof(SessionAudience)))
        {
            return true;
        }
        if (fieldType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Any(inner => (Nullable.GetUnderlyingType(inner.FieldType) ?? inner.FieldType) == typeof(SessionAudience)))
        {
            return true;
        }
        return fieldType.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Any(inner => (Nullable.GetUnderlyingType(inner.PropertyType) ?? inner.PropertyType) == typeof(SessionAudience));
    }
}
