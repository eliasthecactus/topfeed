using System.Xml;
using Microsoft.OData.Edm;
using Microsoft.OData.Edm.Csdl;
using Microsoft.OData.Edm.Vocabularies;
using Microsoft.OData.Edm.Vocabularies.V1;
using TopFeed.Infrastructure.Reporting;

namespace TopFeed.Host.Reporting;

/// <summary>The tables as an OData model: what $metadata says, and what $filter and the other options are checked against.</summary>
public static class ODataModel
{
    private const string Namespace = "TopFeed";

    public static EdmModel Build(IReadOnlyList<ReportTable> tables)
    {
        var model = new EdmModel();
        model.SetEdmVersion(EdmConstants.EdmVersion4);
        var container = new EdmEntityContainer(Namespace, "Feed");
        model.AddElement(container);
        foreach (var t in tables)
        {
            var type = new EdmEntityType(Namespace, t.Name + "Row");
            for (var i = 0; i < t.Columns.Count; i++)
            {
                var c = t.Columns[i];
                var property = type.AddStructuralProperty(c.Name, KindOf(c.Type), isNullable: i >= t.KeyColumns);
                if (i < t.KeyColumns) type.AddKeys(property);
                Describe(model, property, c.Description);
            }
            model.AddElement(type);
            Describe(model, container.AddEntitySet(t.Name, type), t.Description);
        }
        return model;
    }

    public static string Metadata(IEdmModel model)
    {
        var text = new Utf8Text();
        using (var xml = XmlWriter.Create(text, new XmlWriterSettings { Indent = true }))
            if (!CsdlWriter.TryWriteCsdl(model, xml, out var errors))
                throw new InvalidOperationException("The description of the feed is not valid: " + string.Join("; ", errors.Select(e => e.ErrorMessage)));
        return text.ToString();
    }

    private static EdmPrimitiveTypeKind KindOf(ReportType type) => type switch
    {
        ReportType.Whole => EdmPrimitiveTypeKind.Int64,
        ReportType.Number => EdmPrimitiveTypeKind.Double,
        ReportType.Bool => EdmPrimitiveTypeKind.Boolean,
        ReportType.Time => EdmPrimitiveTypeKind.DateTimeOffset,
        ReportType.Day => EdmPrimitiveTypeKind.Date,
        _ => EdmPrimitiveTypeKind.String,
    };

    private static void Describe(EdmModel model, IEdmVocabularyAnnotatable target, string text)
    {
        var annotation = new EdmVocabularyAnnotation(target, CoreVocabularyModel.DescriptionTerm, new EdmStringConstant(text));
        annotation.SetSerializationLocation(model, EdmVocabularyAnnotationSerializationLocation.Inline);
        model.AddVocabularyAnnotation(annotation);
    }

    /// <summary>Says "utf-8" in the XML header, which is how the text is sent.</summary>
    private sealed class Utf8Text : StringWriter
    {
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
    }
}
