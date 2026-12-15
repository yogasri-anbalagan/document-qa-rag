# Document Q&A with Citations

Upload a text-based PDF, ask a question, and inspect the passage behind the answer.

Built with ASP.NET Core (.NET 10), PdfPig, and Ollama running Qwen2.5 1.5B.

## Run in GitHub Codespaces

1. Install Ollama in the Codespace.
2. In one terminal, run `ollama serve`.
3. In another terminal, run `ollama pull qwen2.5:1.5b`.
4. From the repository root, start the app:

   ```bash
   dotnet run --project src/DocumentQa --no-launch-profile -- --urls http://0.0.0.0:5081
   ```

5. In the Codespaces Ports tab, open port 5081 in the browser.
6. Upload a text-based PDF, enter a question, and expand the retrieved passage for the cited page.

## How it works

The app extracts PDF text by page, splits it into overlapping chunks, and ranks
the chunks by keyword overlap. Ollama proposes an answer and a supporting page.
The app checks that the page was retrieved and formats the citation.

## Current limitations

- Uploaded documents are indexed in memory. Upload them again after restarting the app.
- PDF extraction requires selectable text. Scanned documents need OCR first.
- The page check verifies that the cited page was retrieved. The reader can
  expand the passage to check whether it supports the answer.