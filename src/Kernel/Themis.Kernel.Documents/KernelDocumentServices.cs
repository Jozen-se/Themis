using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;

namespace Themis.Kernel.Documents;

/// <summary>Registers the state machine engine, the inventory adjustment, stock status change and manual journal commands (drafts, POST and REVERSE) and reads, the numbering service, and since milestone 3 step 4 the attachments with their store. Called by the composition root only.</summary>
internal static class KernelDocumentServices
{
    public static IServiceCollection AddKernelDocuments(this IServiceCollection services)
    {
        // C-17 (P31-5): the kernel's document types with those of every module the composition root registers as ModuleDocumentTypes.
        services.TryAddSingleton(provider => new DocumentTypeCatalogue(provider.GetServices<ModuleDocumentTypes>()));
        services.AddSingleton<IDocumentStateMachine, DocumentStateMachine>();
        services.AddSingleton<INumberSeriesService, NumberSeriesService>();
        // S5-7 (D-90): the classified fields, which the contract below keeps out of its events; the same registration as beside the audit store.
        services.TryAddSingleton(provider => new PersonalDataCatalogue(provider.GetServices<ModuleClassifiedFields>()));
        // C-8 (P31-6): the contract through which a process module reaches the documents of its own types.
        services.AddSingleton<IModuleDocuments, ModuleDocuments>();
        // R-DOC-01 (D-77, RR-45): after a change of format a series can form a number it already gave; the unique index refuses it and the counter keeps its place.
        services.AddSingleton(new UniqueConstraintRule("ux_document_company_type_number", NumberAlreadyIssued.RuleId, NumberAlreadyIssued.Code, NumberAlreadyIssued.Message("document")));
        services.AddScoped<ICommandHandler<CreateInventoryAdjustment, InventoryAdjustmentView>, CreateInventoryAdjustmentHandler>();
        services.AddScoped<ICommandHandler<UpdateInventoryAdjustment, InventoryAdjustmentView>, UpdateInventoryAdjustmentHandler>();
        services.AddScoped<ICommandHandler<DiscardInventoryAdjustment, InventoryAdjustmentView>, DiscardInventoryAdjustmentHandler>();
        services.AddScoped<ICommandHandler<PostInventoryAdjustment, InventoryAdjustmentView>, PostInventoryAdjustmentHandler>();
        services.AddScoped<ICommandHandler<ReverseInventoryAdjustment, InventoryAdjustmentView>, ReverseInventoryAdjustmentHandler>();
        services.AddSingleton<ICommandValidator<CreateInventoryAdjustment>, CreateInventoryAdjustmentValidator>();
        services.AddSingleton<ICommandValidator<UpdateInventoryAdjustment>, UpdateInventoryAdjustmentValidator>();
        services.AddSingleton<ICommandValidator<ReverseInventoryAdjustment>, ReverseInventoryAdjustmentValidator>();
        // Build Brief, Authorisation: a command on an existing record takes its scope from the record.
        services.AddSingleton<IScopeResolver<UpdateInventoryAdjustment>, InventoryAdjustmentScopeResolver>();
        services.AddSingleton<IScopeResolver<DiscardInventoryAdjustment>, InventoryAdjustmentScopeResolver>();
        services.AddSingleton<IScopeResolver<PostInventoryAdjustment>, InventoryAdjustmentScopeResolver>();
        services.AddSingleton<IScopeResolver<ReverseInventoryAdjustment>, InventoryAdjustmentScopeResolver>();
        services.AddScoped<IQueryHandler<GetInventoryAdjustment, InventoryAdjustmentView>, GetInventoryAdjustmentHandler>();
        // Milestone 2 step 10 (P10-2): the stock status change commands and read.
        services.AddScoped<ICommandHandler<CreateStockStatusChange, StockStatusChangeView>, CreateStockStatusChangeHandler>();
        services.AddScoped<ICommandHandler<UpdateStockStatusChange, StockStatusChangeView>, UpdateStockStatusChangeHandler>();
        services.AddScoped<ICommandHandler<DiscardStockStatusChange, StockStatusChangeView>, DiscardStockStatusChangeHandler>();
        services.AddScoped<ICommandHandler<PostStockStatusChange, StockStatusChangeView>, PostStockStatusChangeHandler>();
        services.AddScoped<ICommandHandler<ReverseStockStatusChange, StockStatusChangeView>, ReverseStockStatusChangeHandler>();
        services.AddSingleton<ICommandValidator<CreateStockStatusChange>, CreateStockStatusChangeValidator>();
        services.AddSingleton<ICommandValidator<UpdateStockStatusChange>, UpdateStockStatusChangeValidator>();
        services.AddSingleton<ICommandValidator<ReverseStockStatusChange>, ReverseStockStatusChangeValidator>();
        services.AddSingleton<IScopeResolver<UpdateStockStatusChange>, StockStatusChangeScopeResolver>();
        services.AddSingleton<IScopeResolver<DiscardStockStatusChange>, StockStatusChangeScopeResolver>();
        services.AddSingleton<IScopeResolver<PostStockStatusChange>, StockStatusChangeScopeResolver>();
        services.AddSingleton<IScopeResolver<ReverseStockStatusChange>, StockStatusChangeScopeResolver>();
        services.AddScoped<IQueryHandler<GetStockStatusChange, StockStatusChangeView>, GetStockStatusChangeHandler>();
        // Milestone 2 step 11 (P11-2): the manual journal commands and read.
        services.AddScoped<ICommandHandler<CreateManualJournal, ManualJournalView>, CreateManualJournalHandler>();
        services.AddScoped<ICommandHandler<UpdateManualJournal, ManualJournalView>, UpdateManualJournalHandler>();
        services.AddScoped<ICommandHandler<DiscardManualJournal, ManualJournalView>, DiscardManualJournalHandler>();
        services.AddScoped<ICommandHandler<PostManualJournal, ManualJournalView>, PostManualJournalHandler>();
        services.AddScoped<ICommandHandler<ReverseManualJournal, ManualJournalView>, ReverseManualJournalHandler>();
        services.AddSingleton<ICommandValidator<CreateManualJournal>, CreateManualJournalValidator>();
        services.AddSingleton<ICommandValidator<UpdateManualJournal>, UpdateManualJournalValidator>();
        services.AddSingleton<ICommandValidator<ReverseManualJournal>, ReverseManualJournalValidator>();
        services.AddSingleton<IScopeResolver<UpdateManualJournal>, ManualJournalScopeResolver>();
        services.AddSingleton<IScopeResolver<DiscardManualJournal>, ManualJournalScopeResolver>();
        services.AddSingleton<IScopeResolver<PostManualJournal>, ManualJournalScopeResolver>();
        services.AddSingleton<IScopeResolver<ReverseManualJournal>, ManualJournalScopeResolver>();
        services.AddScoped<IQueryHandler<GetManualJournal, ManualJournalView>, GetManualJournalHandler>();
        // Milestone 3 step 4 (D-89, R-ATT-01): ATTACHMENT.CREATE, the reads, the content store and the bind the commands of an owner use.
        services.AddScoped<ICommandHandler<CreateAttachment, AttachmentView>, CreateAttachmentHandler>();
        services.AddSingleton<ICommandValidator<CreateAttachment>, CreateAttachmentValidator>();
        services.AddSingleton<IAttachmentContentStore, PostgresAttachmentContentStore>();
        services.AddSingleton<IScopeResolver<GetAttachment>, AttachmentScopeResolver>();
        services.AddSingleton<IScopeResolver<GetAttachmentContent>, AttachmentScopeResolver>();
        services.AddScoped<IQueryHandler<GetAttachment, AttachmentView>, GetAttachmentHandler>();
        services.AddScoped<IQueryHandler<ListAttachments, IReadOnlyList<AttachmentView>>, ListAttachmentsHandler>();
        services.AddScoped<IQueryHandler<GetAttachmentContent, FileContent>, GetAttachmentContentHandler>();
        services.TryAddSingleton<IAttachmentBindSeam, NoAttachmentBindSeam>();
        services.AddSingleton<IAttachmentBinding, AttachmentBinding>();
        // Milestone 3 step 5 (S5-9, S5-11, D-90): the open documents guards, the retention guard and the erasure of the master data commands.
        services.AddSingleton<IDocumentReferences, DocumentReferenceReads>();
        // Milestone 2 step 6: the number series command seam (docs/development/test-seams.md); the integration tests register theirs first.
        services.TryAddSingleton<INumberSeriesCommandSeam, NoNumberSeriesCommandSeam>();
        // Milestone 2 step 6 (P6-2, P6-6): the number series commands and reads.
        services.AddNumberSeriesCommands();
        return services;
    }
}
