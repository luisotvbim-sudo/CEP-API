namespace CepApi.Domain;

public static class EmploymentTypeResolver
{
    // TODO junção T2: ler person.EmploymentType ?? EmploymentType.Clt após integrar o cadastro.
    public static EmploymentType Resolve(WorkforcePerson person) => EmploymentType.Clt;
}
