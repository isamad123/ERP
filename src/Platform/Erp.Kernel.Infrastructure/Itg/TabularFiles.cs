using Erp.Kernel.Contracts.Itg;

namespace Erp.Kernel.Infrastructure.Itg;

/// <summary><see cref="ITabularFiles"/> over the import engine's file reader, so another module reads files with the same limits and checks.</summary>
internal sealed class TabularFiles : ITabularFiles
{
    public string? Detect(byte[] content, string fileName) => ImportFileReader.Detect(content, fileName);

    public ITabularFile Open(byte[] content, string format, char? delimiter, string? sheet, long maxUploadBytes, int maxRows)
    {
        ArgumentNullException.ThrowIfNull(content);
        try
        {
            return new Wrapper(ImportFileReader.Open(content, format, new TemplateMapping(delimiter, sheet, 1, []), ImportLimits.For(maxUploadBytes, maxRows)));
        }
        catch (ImportFileException ex)
        {
            throw new TabularFileException(ex.Message);
        }
    }

    private sealed class Wrapper(ImportSheet sheet) : ITabularFile
    {
        public IReadOnlyList<string> Headers => sheet.Headers;

        public IEnumerable<(int RowNo, string?[] Cells)> Rows()
        {
            IEnumerator<(int RowNo, string?[] Cells)> inner;
            try
            {
                inner = sheet.Rows().GetEnumerator();
            }
            catch (ImportFileException ex)
            {
                throw new TabularFileException(ex.Message);
            }

            using (inner)
            {
                while (true)
                {
                    try
                    {
                        if (!inner.MoveNext())
                        {
                            yield break;
                        }
                    }
                    catch (ImportFileException ex)
                    {
                        throw new TabularFileException(ex.Message);
                    }

                    yield return inner.Current;
                }
            }
        }

        public void Dispose() => sheet.Dispose();
    }
}
