using HrAssistant.Api.Models;
using HrAssistant.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace HrAssistant.Api.Controllers;

[ApiController]
[Route("api/ask")]
public sealed class AskController : ControllerBase
{
    private readonly IRagOrchestrator _orchestrator;
    private readonly ILogger<AskController> _logger;

    public AskController(IRagOrchestrator orchestrator, ILogger<AskController> logger)
    {
        _orchestrator = orchestrator;
        _logger = logger;
    }

    /// <summary>POST /api/ask — embed the question, vector-search HR policy chunks, and return
    /// a grounded answer with source citations (or the "don't know" fallback).</summary>
    [HttpPost]
    [ProducesResponseType(typeof(AskResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<AskResult>> Ask([FromBody] AskRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Question))
        {
            return BadRequest("question is required.");
        }

        _logger.LogInformation(
            "Received question from UserId={UserId} Department={Department}",
            request.UserId,
            request.Department);

        var result = await _orchestrator.AskAsync(request.Question, request.UserId, request.Department, request.ConversationId, cancellationToken);
        return Ok(result);
    }
}
