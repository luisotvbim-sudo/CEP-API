namespace CepApi.Domain;

public static class EmploymentTypeResolver
{
    public static EmploymentType Resolve(WorkforcePerson person) => person.EmploymentType;
}
