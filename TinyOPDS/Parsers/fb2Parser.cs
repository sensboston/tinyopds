/*
 * This file is part of TinyOPDS server project
 * https://github.com/sensboston/tinyopds
 *
 * Copyright (c) 2013-2025 SeNSSoFT
 * SPDX-License-Identifier: MIT
 *
 * Native FB2 parser without external dependencies - optimized version
 *
 */

using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using System.Drawing;
using System.Globalization;
using System.Text.RegularExpressions;

using TinyOPDS.Data;

namespace TinyOPDS.Parsers
{
    public class FB2Parser : BookParser
    {
        private readonly XNamespace fb2Ns = "http://www.gribuser.ru/xml/fictionbook/2.0";
        private static readonly Regex NumericEntityRegex = new Regex(@"&#(\d+);", RegexOptions.Compiled);
        private static readonly Regex UnescapedAmpRegex = new Regex(@"&(?!(amp|lt|gt|quot|apos);)", RegexOptions.Compiled);

        public override Book Parse(Stream stream, string fileName)
        {
            Book book = new Book(fileName);

            try
            {
                if (stream.CanSeek)
                {
                    book.DocumentSize = (UInt32)stream.Length;
                }
                else
                {
                    book.DocumentSize = 0;
                }
            }
            catch
            {
                book.DocumentSize = 0;
            }

            try
            {
                // Read only description block
                var description = ReadDescriptionBlock(stream, fileName);
                if (description != null)
                {
                    // Parse description content
                    ParseDescriptionContent(description, book, fileName);
                }
                else
                {
                    Log.WriteLine(LogLevel.Warning, "No description block found in {0}", fileName);
                }
            }
            catch (Exception e)
            {
                Log.WriteLine(LogLevel.Error, "Book.Parse() exception {0} on file: {1}", e.Message, fileName);
            }

            EnsureValidDates(book, fileName);

            return book;
        }

        /// <summary>
        /// This method MUST be called before returning any Book object
        /// </summary>
        private void EnsureValidDates(Book book, string fileName)
        {
            DateTime fileDate = DateParser.GetFileDate(fileName);

            // Validate BookDate
            if (book.BookDate == DateTime.MinValue ||
                book.BookDate == default ||
                book.BookDate.Year <= 1 ||
                book.BookDate.Year < 1800 ||
                book.BookDate.Year > DateTime.Now.Year + 10)
            {
                book.BookDate = fileDate;
            }

            // Validate DocumentDate
            if (book.DocumentDate == DateTime.MinValue ||
                book.DocumentDate == default ||
                book.DocumentDate.Year <= 1)
            {
                Log.WriteLine(LogLevel.Info,
                    "Invalid or missing DocumentDate for {0}, using file date", fileName);
                book.DocumentDate = fileDate;
            }

            // Generate ID if missing
            if (string.IsNullOrEmpty(book.ID))
            {
                book.ID = Utils.CreateGuid(Utils.IsoOidNamespace, fileName).ToString();
                book.DocumentIDTrusted = false;
                Log.WriteLine(LogLevel.Info, "No document ID found in FB2, generated: {0} for file: {1}",
                    book.ID, fileName);
            }

            // Final safety check - should never happen after above validations
            if (book.BookDate.Year <= 1 || book.DocumentDate.Year <= 1)
            {
                Log.WriteLine(LogLevel.Error,
                    "CRITICAL: Date validation failed for {0}, forcing current date", fileName);
                book.BookDate = DateTime.Now;
                book.DocumentDate = DateTime.Now;
            }
        }

        private XElement ReadDescriptionBlock(Stream stream, string fileName)
        {
            try
            {
                const int chunkSize = 8192;
                const string closingTag = "</description>";
                var buffer = new byte[chunkSize];
                var sb = new StringBuilder(chunkSize);
                bool foundDescription = false;

                if (stream.CanSeek)
                {
                    stream.Position = 0;
                }

                // Read first chunk to detect encoding without requiring stream.CanSeek / stream.Length
                int firstBytes = stream.Read(buffer, 0, Math.Min(1024, chunkSize));
                if (firstBytes == 0)
                {
                    Log.WriteLine(LogLevel.Warning, "Empty stream in file: {0}", fileName);
                    return null;
                }

                Encoding encoding = DetectEncoding(Encoding.UTF8.GetString(buffer, 0, firstBytes));
                sb.Append(encoding.GetString(buffer, 0, firstBytes));

                string content = null;
                int searchStart = 0;

                while (true)
                {
                    string current = sb.ToString(searchStart, sb.Length - searchStart);
                    int relIdx = current.IndexOf(closingTag, StringComparison.OrdinalIgnoreCase);
                    if (relIdx >= 0)
                    {
                        foundDescription = true;
                        int descEnd = searchStart + relIdx + closingTag.Length;
                        content = sb.ToString(0, descEnd);
                        break;
                    }

                    // Safety check - don't read more than 64KB for description
                    if (sb.Length > 1024 * 64)
                    {
                        Log.WriteLine(LogLevel.Warning, "Description block too large in file: {0}", fileName);
                        break;
                    }

                    searchStart = Math.Max(0, sb.Length - closingTag.Length);

                    int bytesRead = stream.Read(buffer, 0, chunkSize);
                    if (bytesRead == 0) break;

                    sb.Append(encoding.GetString(buffer, 0, bytesRead));
                }

                if (!foundDescription)
                {
                    Log.WriteLine(LogLevel.Warning, "No description block found in file: {0}", fileName);
                    return null;
                }

                // Fix XML encoding issues
                string xmlContent = FixXmlEncoding(content);
                var doc = XDocument.Parse(xmlContent + "</FictionBook>");
                return doc.Root?.Element(fb2Ns + "description");
            }
            catch (Exception ex)
            {
                Log.WriteLine(LogLevel.Error, "Failed to read description block for {0}: {1}", fileName, ex.Message);
                return null;
            }
        }

        private string FixXmlEncoding(string xmlText)
        {
            // Remove BOM if present
            if (xmlText.Length > 0 && xmlText[0] == '\ufeff')
            {
                xmlText = xmlText.Substring(1);
            }

            // First decode numeric HTML entities (excluding XML-reserved '<', '>', '&')
            if (xmlText.Contains("&#"))
            {
                xmlText = NumericEntityRegex.Replace(xmlText, match =>
                {
                    if (int.TryParse(match.Groups[1].Value, out int code) &&
                        code != 38 && code != 60 && code != 62 && code > 0 && code <= 0xFFFF)
                    {
                        return ((char)code).ToString();
                    }
                    return match.Value;
                });
            }

            // Fix broken paragraph tags in annotations
            xmlText = FixBrokenParagraphs(xmlText);

            // Then escape unescaped ampersands (but not already escaped ones)
            xmlText = UnescapedAmpRegex.Replace(xmlText, "&amp;");

            return xmlText;
        }

        private string FixBrokenParagraphs(string xmlText)
        {
            // Find annotations and fix them
            int annotationStart = xmlText.IndexOf("<annotation>");
            if (annotationStart >= 0)
            {
                int annotationEnd = xmlText.IndexOf("</annotation>");
                if (annotationEnd > annotationStart)
                {
                    string before = xmlText.Substring(0, annotationStart);
                    string annotation = xmlText.Substring(annotationStart, annotationEnd - annotationStart + 13);
                    string after = xmlText.Substring(annotationEnd + 13);

                    // Fix broken paragraphs in annotation
                    annotation = Regex.Replace(annotation, @"<p>([^<]*(?:<(?!/?p|empty-line)[^>]*>[^<]*)*)<(?=p>|empty-line)", "<p>$1</p><");

                    xmlText = before + annotation + after;
                }
            }

            return xmlText;
        }

        private Encoding DetectEncoding(string xmlStart)
        {
            try
            {
                if (xmlStart.Contains("encoding="))
                {
                    int encStart = xmlStart.IndexOf("encoding=\"") + 10;
                    if (encStart > 10)
                    {
                        int encEnd = xmlStart.IndexOf('"', encStart);
                        if (encEnd > encStart)
                        {
                            string encodingName = xmlStart.Substring(encStart, encEnd - encStart);
                            return Encoding.GetEncoding(encodingName);
                        }
                    }
                }
            }
            catch
            {
                // Fallback to UTF-8
            }

            return Encoding.UTF8;
        }

        private void ParseDescriptionContent(XElement description, Book book, string fileName)
        {
            // Parse title-info FIRST (contains book date)
            var titleInfo = description.Element(fb2Ns + "title-info");
            if (titleInfo != null)
            {
                ParseTitleInfo(titleInfo, book, fileName);
            }

            // Parse document-info SECOND (contains document date, NOT book date)
            var documentInfo = description.Element(fb2Ns + "document-info");
            if (documentInfo != null)
            {
                ParseDocumentInfo(documentInfo, book, fileName);
            }

            // Parse publish-info THIRD (can override book date if more accurate)
            var publishInfo = description.Element(fb2Ns + "publish-info");
            if (publishInfo != null)
            {
                ParsePublishInfo(publishInfo, book, fileName);
            }

            // NOTE: Date validation moved to EnsureValidDates() which is ALWAYS called
        }

        private void ParseTitleInfo(XElement titleInfo, Book book, string fileName)
        {
            // Genres
            var genres = titleInfo.Elements(fb2Ns + "genre").Select(g => g.Value).ToList();
            if (genres.Any())
            {
                book.Genres = genres;
            }

            // Authors
            var authors = titleInfo.Elements(fb2Ns + "author");
            if (authors.Any())
            {
                book.Authors = new List<string>();
                foreach (var author in authors)
                {
                    string authorName = ParsePersonName(author);
                    if (!string.IsNullOrEmpty(authorName))
                    {
                        book.Authors.Add(authorName);
                    }
                }
            }

            // Book title
            var bookTitle = titleInfo.Element(fb2Ns + "book-title")?.Value;
            if (!string.IsNullOrEmpty(bookTitle))
            {
                book.Title = bookTitle;
            }

            // Annotation
            var annotation = titleInfo.Element(fb2Ns + "annotation");
            if (annotation != null)
            {
                book.Annotation = ExtractTextFromAnnotation(annotation);
            }

            // Date - this is the BOOK creation date
            var date = titleInfo.Element(fb2Ns + "date");
            if (date != null)
            {
                book.BookDate = DateParser.ParseFB2Date(date, fileName);
            }
            // If no date, EnsureValidDates() will handle it

            // Language
            var lang = titleInfo.Element(fb2Ns + "lang")?.Value;
            if (!string.IsNullOrEmpty(lang))
            {
                book.Language = lang;
            }

            // Translators
            var translators = titleInfo.Elements(fb2Ns + "translator");
            if (translators.Any())
            {
                book.Translators = new List<string>();
                foreach (var translator in translators)
                {
                    string translatorName = ParsePersonName(translator);
                    if (!string.IsNullOrEmpty(translatorName))
                    {
                        book.Translators.Add(translatorName);
                    }
                }
            }

            // Sequences (series): all of them, a book can be in a series of the author and in a series
            // of the edition, or in variants of one series name
            foreach (var sequence in titleInfo.Elements(fb2Ns + "sequence"))
            {
                var seqName = sequence.Attribute("name")?.Value?.Capitalize(true).NormalizeSequenceName();
                if (string.IsNullOrEmpty(seqName)) continue;
                if (book.Sequences.Any(s => s.Name.SequenceKey() == seqName.SequenceKey())) continue;

                uint.TryParse(sequence.Attribute("number")?.Value?.Trim(), out uint num);
                book.Sequences.Add(new BookSequenceInfo(seqName, num));
            }

            var coverpage = titleInfo.Element(fb2Ns + "coverpage");
        }

        private void ParseDocumentInfo(XElement documentInfo, Book book, string fileName)
        {
            // Extract document ID from FB2
            var documentId = documentInfo.Element(fb2Ns + "id")?.Value;
            if (!string.IsNullOrEmpty(documentId))
            {
                // Clean up the ID (remove any whitespace or extra characters)
                documentId = documentId.Trim();

                // Set the ID - the setter in Book.cs will validate if it's a trusted GUID
                book.ID = documentId;
            }

            // Document date - FIXED: use DocumentDate, NOT BookDate!
            var date = documentInfo.Element(fb2Ns + "date");
            if (date != null)
            {
                book.DocumentDate = DateParser.ParseFB2Date(date, fileName);
            }
            // If no date, EnsureValidDates() will handle it

            // Version
            var version = documentInfo.Element(fb2Ns + "version")?.Value;
            if (!string.IsNullOrEmpty(version) && float.TryParse(version, NumberStyles.Any, CultureInfo.InvariantCulture, out float ver))
            {
                book.Version = ver;
            }
        }

        private void ParsePublishInfo(XElement publishInfo, Book book, string fileName)
        {
            // Year from publish-info can be more accurate than from title-info
            var year = publishInfo.Element(fb2Ns + "year")?.Value;
            if (!string.IsNullOrEmpty(year) && int.TryParse(year, out int yearNum))
            {
                // Validate the year
                if (yearNum > 1800 && yearNum <= DateTime.Now.Year)
                {
                    // Use publish year if book date is clearly invalid
                    if (book.BookDate == DateTime.MinValue ||
                        book.BookDate == default ||
                        book.BookDate.Year <= 1)
                    {
                        book.BookDate = new DateTime(yearNum, 1, 1);
                        Log.WriteLine(LogLevel.Info, "Using publish year {0} for book date in {1}", yearNum, fileName);
                    }
                    // Or if publish year seems more reasonable than parsed date
                    else if (book.BookDate.Year < 1800 || book.BookDate.Year > DateTime.Now.Year + 10)
                    {
                        book.BookDate = new DateTime(yearNum, 1, 1);
                        Log.WriteLine(LogLevel.Info, "Replacing suspicious book date with publish year {0} in {1}", yearNum, fileName);
                    }
                }
            }

            // Publisher and ISBN could be stored if Book class had these fields
            // For now, we just parse them for validation
            _ = publishInfo.Element(fb2Ns + "publisher")?.Value;
            _ = publishInfo.Element(fb2Ns + "isbn")?.Value;
        }

        private string ParsePersonName(XElement person)
        {
            var firstName = person.Element(fb2Ns + "first-name")?.Value ?? "";
            var middleName = person.Element(fb2Ns + "middle-name")?.Value ?? "";
            var lastName = person.Element(fb2Ns + "last-name")?.Value ?? "";
            var nickName = person.Element(fb2Ns + "nickname")?.Value ?? "";

            // Build name in format: LastName FirstName MiddleName
            var nameParts = new List<string>();

            if (!string.IsNullOrEmpty(lastName))
            {
                nameParts.Add(lastName.Trim().Capitalize());
            }

            if (!string.IsNullOrEmpty(firstName))
            {
                nameParts.Add(firstName.Trim().Capitalize());
            }

            if (!string.IsNullOrEmpty(middleName))
            {
                nameParts.Add(middleName.Trim().Capitalize());
            }

            // Use nickname if no other name parts
            if (nameParts.Count == 0 && !string.IsNullOrEmpty(nickName))
            {
                nameParts.Add(nickName.Trim().Capitalize());
            }

            return string.Join(" ", nameParts);
        }

        private string ExtractTextFromAnnotation(XElement annotation)
        {
            var sb = new StringBuilder();

            foreach (var node in annotation.DescendantNodes())
            {
                if (node is XText textNode)
                {
                    sb.Append(textNode.Value);
                }
            }

            return sb.ToString().Trim();
        }

        public override Image GetCoverImage(Stream stream, string fileName)
        {
            Image image = null;
            try
            {
                XDocument xml = null;

                // Parse full file for cover extraction
                if (!stream.CanSeek)
                {
                    using (var memoryStream = new MemoryStream())
                    {
                        stream.CopyTo(memoryStream);
                        memoryStream.Position = 0;
                        xml = ParseFullDocument(memoryStream, fileName);
                    }
                }
                else
                {
                    stream.Position = 0;
                    xml = ParseFullDocument(stream, fileName);
                }

                if (xml == null) return null;

                // Get namespaces from document
                XNamespace fb2Namespace = xml.Root?.Name.Namespace ?? XNamespace.None;
                XNamespace xlinkNs = "http://www.w3.org/1999/xlink";

                // Find coverpage in title-info
                var titleInfo = xml.Root?.Element(fb2Namespace + "description")?.Element(fb2Namespace + "title-info");
                if (titleInfo == null) return null;

                var coverpage = titleInfo.Element(fb2Namespace + "coverpage");
                if (coverpage == null) return null;

                // Get image href - FB2 uses xlink:href
                var imageElement = coverpage.Element(fb2Namespace + "image");
                if (imageElement == null) return null;

                string href = imageElement.Attribute(xlinkNs + "href")?.Value ??
                             imageElement.Attribute("href")?.Value ?? // fallback for non-standard FB2
                             imageElement.Attribute("l:href")?.Value; // sometimes used in broken files

                if (string.IsNullOrEmpty(href)) return null;

                // Remove # prefix if present
                if (href.StartsWith("#"))
                    href = href.Substring(1);

                // Find binary element with this id
                var binaries = xml.Root.Elements(fb2Namespace + "binary");
                foreach (var binary in binaries)
                {
                    var id = binary.Attribute("id")?.Value;
                    if (id == href)
                    {
                        // Get content type if available
                        var contentType = binary.Attribute("content-type")?.Value ?? "image/jpeg";

                        // Decode base64 image
                        string base64Data = binary.Value.Replace("\r", "").Replace("\n", "").Replace(" ", "");

                        try
                        {
                            byte[] imageData = Convert.FromBase64String(base64Data);

                            using (var memStream = new MemoryStream(imageData))
                            {
                                image = Image.FromStream(memStream);

                                // Resize to standard cover size
                                image = image.Resize(CoverImage.CoverSize);
                            }
                        }
                        catch (FormatException)
                        {
                            Log.WriteLine(LogLevel.Warning, "Invalid base64 image data for {0}", fileName);
                        }
                        break;
                    }
                }
            }
            catch (Exception e)
            {
                Log.WriteLine(LogLevel.Error, "GetCoverImage() exception {0} on file: {1}", e.Message, fileName);
            }
            return image;
        }

        private XDocument ParseFullDocument(Stream stream, string fileName)
        {
            try
            {
                // Simple full document parsing for cover extraction
                stream.Position = 0;
                return XDocument.Load(stream);
            }
            catch
            {
                // Try with encoding detection
                try
                {
                    stream.Position = 0;
                    byte[] buffer = new byte[1024];
                    int bytesRead = stream.Read(buffer, 0, Math.Min(buffer.Length, (int)stream.Length));
                    string start = Encoding.UTF8.GetString(buffer, 0, bytesRead);

                    Encoding encoding = DetectEncoding(start);

                    stream.Position = 0;
                    using (var reader = new StreamReader(stream, encoding, false, 1024, true))
                    {
                        string xmlStr = reader.ReadToEnd();
                        return XDocument.Parse(xmlStr, LoadOptions.PreserveWhitespace);
                    }
                }
                catch (Exception ex)
                {
                    Log.WriteLine(LogLevel.Warning, "Error parsing full document for {0}: {1}", fileName, ex.Message);
                    return null;
                }
            }
        }
    }
}