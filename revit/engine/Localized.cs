namespace Archi.Revit.Engine;

/// <summary>
/// What a Revit in Russian and the models made in it call things. The names of template files and the words of ready parameters depend on the
/// language of Revit, and without them the commands that begin from a template would find nothing there. This is data to compare with and never
/// anything that is told: it is the only file of the add-in that is not in English. Another language is added the same way, beside the English names.
/// </summary>
static class Localized
{
    /// <summary>What the names of all metric templates begin with.</summary>
    public const string Metric = "Метрическая система, ";

    public const string Window = "окно", Door = "дверь", WallBased = "типовая модель на основе стены", GenericModel = "типовая модель", FaceBased = "типовая модель на основе грани",
        LineBased = "типовая модель на основе линий", Adaptive = "адаптивная типовая модель", Profile = "профиль", FloorBased = "типовая модель на основе пола", CeilingBased = "типовая модель на основе потолка",
        RoofBased = "типовая модель на основе крыши";

    public const string TitleBlock = "Новый размер, метрическая система", GridHead = "заголовок сетки", LevelHead = "заголовок уровня", SectionHead = "заголовок разреза", CalloutHead = "заголовок фрагмента",
        ViewTitle = "название вида", SpotElevation = "обозначение высотной отметки", Annotation = "типовая аннотация", DoorTag = "марка двери", WindowTag = "марка окна", RoomTag = "марка помещения",
        MultiCategoryTag = "марка нескольких категорий", GenericTag = "типовая марка";

    /// <summary>What an untouched project says of itself.</summary>
    public static readonly string[] Samples = ["Наименование проекта", "Номер проекта", "Владелец", "Статус проекта", "Укажите адрес", "Дата выпуска"];

    /// <summary>The word of the library of appearances for what belongs to no section.</summary>
    public const string Default = "По умолчанию";

    /// <summary>Russian capitals that look like the Latin ones of <see cref="LatinLetters"/>, each in its place: classes of steel are written in both.</summary>
    public const string LookAlikeLetters = "АВСЕНКМОРТХУ", LatinLetters = "ABCEHKMOPTXY";

    /// <summary>Parts of regular expressions: parameters of rooms and materials by their names, in Russian and Kazakh.</summary>
    public const string Flat = "квартир|пәтер", NotFlat = "тип|площ|кол-во|колич|число|коэф|комнат|этаж|секц", Purpose = "назначен|тип помещ|функци|мақсат", Number = "номер|№", Air = "воздух|воздуш|\\bауа\\b";
}
